using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using InkCanvasForPDF.Board;
using InkCanvasForPDF.Board.Helpers;
using InkCanvasForPDF.Controls;
using InkCanvasForPDF.Models;
using InkCanvasForPDF.Services;
using InkCanvasForPDF.ViewModels;

namespace InkCanvasForPDF;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();
    private ScrollViewer? _pdfScrollViewer;
    private ScrollViewer? _thumbScrollViewer;
    private bool _pendingThumbnailScrollToCurrent;   // 面板打开后待滚到当前页（布局完成消费一次）
    private bool _thumbnailClosing;                  // 缩略图面板滑出动画进行中标志
    private bool _isTouchZooming;
    // 双指手势类型锁存（改动A）：用累计量判定 pan/zoom 并锁存一次手势，防单帧抖动把平移误判成缩放而掐掉平移惯性
    private enum TouchGestureKind { Undecided, Pan, Zoom }
    private TouchGestureKind _touchGesture = TouchGestureKind.Undecided;
    // 触摸计数 + 墨迹抑制（改动B）：非鼠标状态（IsInkMode）下第二指落下即停墨，让双指走平移/缩放
    private readonly Dictionary<int, TouchDevice> _pdfActiveTouchIds = new();   // PDF 视图当前按下的触摸 id → 设备（判活清理用）
    private bool _inkGestureSuppressed;                          // 双指手势期间已压低墨迹
    // 触摸平移/缩放全部由本类接管（PanningMode=None）：ScrollViewer 内置平移不看手指数，单指会抢书写，
    // 且换指瞬间质心跳变会把一帧大位移一次性吃进去 → 视图突跳；改为按手指数门控 + 实时质心锚点。
    private readonly Dictionary<int, Point> _pdfTouchPoints = new();   // 活动手指在 PagesScrollViewer 坐标系的位置（算实时质心）
    private bool _pdfTouchSetChanged;   // 本帧手指集合发生变化（加/抬指）→ 跳过一帧，防质心/平移量突变跳视图
    private bool _pdfPanAllowed;        // 本手势已由本类接管平移（供惯性判定；手指全抬后计数已清零，必须另存）
    // 触摸入口委托（Down/Move/Up 全挂外层视口 PagesScrollViewer，与旧版一致：页面内和空白区都能收到）
    private EventHandler<TouchEventArgs>? _pdfTouchDownHandler;
    private EventHandler<TouchEventArgs>? _pdfTouchMoveHandler;
    private EventHandler<TouchEventArgs>? _pdfTouchUpHandler;
    private const double PanInertiaDeceleration = 0.0015;   // 双指平移甩动惯性减速度（DIP/ms²，0.0015：约 1 DIP/ms 初速 ~0.65s 停下，滑行距离约为 0.00096 的 64%）
    private readonly Dictionary<InkCanvas, Binding> _suppressedEditingBindings = new();   // 抑制前保存的 EditingMode 绑定（恢复时接回）
    private readonly Dictionary<InkCanvas, InkCanvasEditingMode> _suppressedEditingModes = new();   // 无绑定时的原模式（恢复用）
    private readonly Dictionary<InkCanvas, int> _suppressedStrokeBase = new();   // 手势抑制开始时的笔画基线（恢复时删掉之后新增的）
    // 停墨保留规则：橡皮已擦内容最早点 ≥100ms 才保留（双指缩放不留痕）；笔画不再保留
    private const long StrokeKeepMinAgeMs = 100;
    // 临时多指书写：单指已写满 100ms 后第二指落下 → 全局临时切多指书写（不断笔），全部抬手 1s 后切回手势
    private const long TempMultiFingerHoldMs = 100;
    private const int TempMultiFingerExitDelayMs = 1000;
    private long _pdfFirstTouchDownMs;                       // 第一指落笔时刻（Environment.TickCount64，0=无）
    private bool _pdfGestureKeepErase;                        // 本次手势是否保留已擦内容（橡皮 ≥100ms）
    private bool _pdfTempMultiFinger;                         // 临时多指书写模式（运行时临时，不改用户设置开关）
    private DispatcherTimer? _tempMultiFingerExitTimer;       // 全部抬手后 1s 切回手势模式
    private bool _gestureEndedCommitWindow;   // 手势已恢复、但晚到的原生提交仍按"丢弃"规则处理（下一次主输入按下即关闭）
    private bool _pendingInkRestore;          // 手势结束后的恢复已排队（防重复调度）
    // 手写笔抬笔提交：TouchUp 只覆盖触摸，笔擦除必须由 StylusUp 补提交（延迟到 Background，含 InkCanvas 收尾的 StrokesChanged）
    private StylusEventHandler? _pageStylusUpHandler;              // 必须是 UIElement.StylusUpEvent 的委托类型，否则 RemoveHandler 抛类型不匹配
    private StylusDownEventHandler? _pageStylusDownHandler;        // 同上（StylusDownEvent）
    private bool _eraserFlushQueued;          // Background 提交已排队（防同帧重复排队）
    private bool _wasHidden;          // 窗口曾最小化：恢复前台时用多帧 Opacity 遮罩掩盖位图纹理重传白闪
    private EventHandler? _restoreFrameHandler;   // 多帧遮罩的渲染帧订阅
    private DispatcherTimer? _restoreMaskTimer;   // 兜底：防帧事件异常导致窗口长期透明
    private const int RestoreMaskFrames = 10;       // 约 165ms（60fps）：渲染目标重建+全量重测+纹理重传
    private const int RestoreMaskTimeoutMs = 400;   // 兜底时限：超过则强制恢复可见
    private const int InkRestoreSliceMs = 8;        // 墨迹恢复时间片：每片让帧一次，圆圈动画不冻结

    // ══════════ 墨迹批注：笔画跟踪 + 面积擦批处理（撤销/提交逐行照抄画板 MW_TimeMachine / MW_BoardCore）══════════
    private enum CommitReason
    {
        UserInput,
        CodeInput,
        ShapeDrawing,   // 形状手绘临时笔画（ICA MW_TimeMachine 同名门：预览擦写不入撤销，抬笔定型后统一提交）
        ShapeRecognition   // 墨迹纠正替换（ICA 同名门：移除手绘 + 加回生成笔画合成一条 ShapeRecognition 历史）
    }

    private CommitReason _currentCommitType = CommitReason.UserInput;
    private StrokeCollection? ReplacedStroke;       // 面积擦原笔画累加器（画板同名字段等价）
    private StrokeCollection? AddedStroke;          // 面积擦拆分笔画累加器
    private StrokeCollection? _eraseTargetStrokes;  // 本批所属页集合
    private int _eraseBatchSerial;                  // 当前擦除批次的出生序号（0 = 无批次）
    private int _eraseBatchSerialSeq;               // 批次序号自增
    private int _gestureEraseBaseSerial;            // 本手势第一指落下时的批次序号（0 = 当时无批次）
    private readonly Dictionary<StrokeCollection, int> _trackedStrokePages = new();
    private readonly HashSet<InkCanvas> _pageInkCanvases = new();                          // 页面画布（切橡皮时统一设置 EraserShape，保证黑板擦指针首显；HashSet 防 Loaded 重复登记，O(1) 查找）
    private readonly HashSet<InkCanvas> _palmEraseCanvases = new();                          // 正在做手掌擦除的页面画布（面积擦历史需走平铺累加器，抬手统一恢复绑定）
    private double _palmEraseScreenSize;                                                     // 手掌擦除洞的屏幕 DIP 宽（0 = 未在手掌擦除；光标与洞等大）
    // 多指书写自绘模式下的手掌手动擦除：设备 → 画布（不改 EditingMode，避免打断其他手指的时间笔锋会话）
    private readonly Dictionary<int, InkCanvas> _palmManualEraseDevices = new();
    private readonly Dictionary<int, Point> _palmManualEraseLastPoint = new();               // 该设备上一个擦除采样点（插值用）
    private readonly Dictionary<int, InkCanvas> _palmNativeEraseDevices = new();              // 原生 EraseByPoint 手掌擦除：设备 → 画布
    private readonly Dictionary<int, double> _palmEraseDeviceWidths = new();                 // 手掌设备 → 接触面积算出的洞宽（屏幕 DIP，多手掌各自独立）
    private readonly Dictionary<InkCanvas, PauseInkToShapeTracker> _pauseTrackers = new();   // 停顿强制识别追踪器（每页画布一个；Unloaded 时释放）
    private readonly Dictionary<PageInkCanvas, Action<Stroke, int>> _selfDrawHandlers = new();   // 时间笔锋自绘笔画提交处理程序（Unloaded 时退订）
    private readonly Dictionary<PageInkCanvas, Action<List<LaserStrokeSnapshot>>> _laserHandlers = new();   // 激光笔淡出消失入撤销栈处理程序（Unloaded 时退订）
    // 多指书写全自绘：这些页画布的 EditingMode 被临时摘绑并置 None（原生命中管线关闭），
    // 关掉多指书写时按保存的原绑定接回。
    private readonly Dictionary<InkCanvas, BindingBase> _selfDrawBindings = new();
    private readonly HashSet<InkCanvas> _selfDrawActive = new();   // 已进入自绘态的画布（含原模式本就为 None 无绑定可摘的情况）
    // ══ 墨迹持久化：标脏 + 300ms 去抖（D2/D3/D4）══
    private readonly HashSet<int> _dirtyPdfPages = new();                 // 待写 PDF 页号（0-based）
    private bool _dirtyBoardInk;                                          // 画板画布待写
    private readonly Dictionary<Stroke, int> _strokePage = new();         // 笔画→页（点变换/属性改标脏用）
    private DispatcherTimer? _inkSaveTimer;
    private readonly HashSet<int> _dirtyThumbPages = new();               // 待刷新缩略图的页号（0-based，墨迹变更去抖）
    private DispatcherTimer? _thumbInkTimer;
    private InkCircleCursor? _inkCursor;                                                    // 自定义墨迹光标（橡皮=黑板擦 / 批注笔尖=与笔尖同形，消除"小一圈"）
    private TouchCursorHider? _touchCursorHider;   // 触控无光标：触摸输入时默认/手形光标 → 空白光标（鼠标保持原光标）
    private double _inkCursorWidth;                                                         // 当前光标宽（屏幕 DIP），变化 ≥0.01 才重建
    private double _inkCursorHeight;                                                        // 当前光标高（屏幕 DIP，荧光笔竖长方形宽高不等）
    private bool _inkCursorIsRect;                                                          // 当前光标是否矩形笔尖（缓存键之一）
    private double _inkCursorRotateDeg;                                                     // 当前光标斜置角（0=不斜，缓存键之一）
    private Color _inkCursorColor;                                                          // 当前光标颜色（缓存键之一：换色/荧光笔 alpha 变化立即重建）


    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
        // 窗口失去焦点：关闭 PDF 墨迹/图形菜单与画板墨迹/图形菜单
        Deactivated += (_, _) =>
        {
            InkBar.CloseMenusOnDeactivate();
            Board.CloseMenusOnDeactivate();
            HideEraserVisual();          // 失焦隐藏画布矢量橡皮视觉
            Board.HideEraserVisual();
        };
        // 墨迹纠正引擎（识别后端 WinRT）。字段初始化器不能引用实例字段，故在构造函数内装配。
        _inkToShape = new InkToShapeEngine(() => _viewModel.InkTool.DrawingAttributes, ApplyShapeReplacement);
        // 设置覆盖层"浮动工具栏显示文字注释"变更 → 同步浮动栏文字；初始也按已保存设置应用一次。
        InkBar.Loaded += (_, _) => InkBar.ApplyFloatBarText(_viewModel.Settings.IsEnableDisPlayFloatBarText);
        SettingsView.FloatBarTextChanged += show => InkBar.ApplyFloatBarText(show);
        // 全应用颜色主题（抄 ICA MW_AutoTheme）：启动应用 + 跟随系统监听；画板随动换 Light/Dark-Board 字典。
        Services.ThemeService.ThemeChanged += () => Board.SetBoardTheme(Services.ThemeService.IsDark);
        Services.ThemeService.Initialize(_viewModel.Settings.Theme, this);
        Services.ThemeService.ApplyAccent(_viewModel.Settings.AccentColor);   // 强调色随启动恢复（设置页改色即时生效）
        // 墨迹栏布局设置（缩放/边距/背景色）：启动应用一次，设置页变更（BarLayoutChanged）实时重放。
        SettingsView.BarLayoutChanged += ApplyBarLayouts;
        ApplyBarLayouts();
        // 显示画笔光标：同步黑板开关（黑板原读独立 ICA Settings.json 导致开关无效）；PDF 侧走 InkTool 绑定即时生效。
        SettingsView.PenCursorChanged += show =>
        {
            Board.PenCursorEnabled = show;
            Board.ApplyPenCursor();
        };
        Board.PenCursorEnabled = _viewModel.Settings.IsShowCursor;
        Board.ApplyPenCursor();
        // 墨迹平滑：同步黑板 FitToCurve（黑板原从不读取该设置导致平滑无效）；PDF 侧走 InkTool 绑定即时生效。
        SettingsView.InkSmoothChanged += show => Board.ApplyFitToCurve(show);
        Board.ApplyFitToCurve(_viewModel.Settings.IsFitToCurve);
        // 压感不再有设置项：PDF 侧跟随墨迹菜单软/硬笔（InkTool.PressureEnabled 计算属性），
        // 画板压感由画板墨迹菜单自管（EnterBoard/页签切换时设置 _pressureEnabled）。
        SettingsView.TimePenGrowMsChanged += _ =>   // 长满时间即时同步 PDF 页面控制器与画板
        {
            RefreshTimePressureArmed();
            Board.ApplyTimePenGrowMs(_viewModel.Settings.TimePenGrowMs);
        };
        Board.ApplyTimePenGrowMs(_viewModel.Settings.TimePenGrowMs);   // 启动即同步一次
        SettingsView.HighlighterPressureChanged += enabled =>          // 荧光笔压力感应即时同步 PDF 与画板
        {
            RefreshTimePressureArmed();
            Board.ApplyHighlighterPressureEnabled(enabled);
        };
        Board.ApplyHighlighterPressureEnabled(_viewModel.Settings.HighlighterPressureEnabled);   // 启动即同步一次
        SettingsView.ShortInkLengthChanged += _ =>   // 墨迹过短关闭笔锋即时同步 PDF 页面控制器与画板
        {
            RefreshTimePressureArmed();
            Board.ApplyShortInkLength(_viewModel.Settings.ShortInkLengthPx);
        };
        Board.ApplyShortInkLength(_viewModel.Settings.ShortInkLengthPx);   // 启动即同步一次
        SettingsView.BrushInkStyleChanged += enabled =>            // 毛笔墨迹样式即时同步画板笔尖
            Board.ApplyBrushInkStyle(enabled);
        Board.ApplyBrushInkStyle(_viewModel.Settings.BrushInkStyleEnabled);   // 启动即同步一次
        SettingsView.HighlighterInkStyleChanged += enabled =>      // 荧光笔墨迹样式即时同步画板笔尖
            Board.ApplyHighlighterInkStyle(enabled);
        Board.ApplyHighlighterInkStyle(_viewModel.Settings.HighlighterInkStyleEnabled);   // 启动即同步一次
        // 触控无光标：仅触摸输入时把默认箭头/手形光标替换为空白光标（Cursors.None），自定义光标（笔尖/黑板擦/钢笔）保持；
        // 判定只看最终生效光标本身，不按工具/模式判定；真实鼠标输入保持原光标。
        _touchCursorHider = new TouchCursorHider(this);
        Closed += (_, _) =>
        {
            _touchCursorHider?.Dispose();
            _touchCursorHider = null;
        };
        SettingsView.PenStyleChanged += style =>   // 笔锋样式全局唯一：设置页改 → 画板即时跟随
        {
            BoardView.Settings.Canvas.InkStyle = style;
            Board.RefreshTimePressureArmed();
            BoardView.SaveSettingsToFile();
        };
        // 启动即同步一次：PDF 设置为笔锋唯一来源，画板跟随（笔锋下拉框已从两处墨迹菜单移除）
        BoardView.Settings.Canvas.InkStyle = _viewModel.Settings.InkStyle;
        Board.RefreshTimePressureArmed();
        // 墨迹识别灵敏度：滑块百分比 = 规范图形与原墨迹的相似度门槛（越大越严格），PDF/画板两侧引擎同步。
        SettingsView.InkToShapeSensitivityChanged += value =>
        {
            double threshold = value / 100.0;
            _inkToShape.SimilarityThreshold = threshold;
            Board.ApplyInkToShapeSensitivity(threshold);
        };
        double inkToShapeThreshold = _viewModel.Settings.InkToShapeSensitivity / 100.0;   // 启动即同步一次
        _inkToShape.SimilarityThreshold = inkToShapeThreshold;
        Board.ApplyInkToShapeSensitivity(inkToShapeThreshold);
        // 停顿强制识别（独立开关，不受墨迹纠正总开关影响）：更新 PDF 引擎门槛 + 重推画板；
        // PDF 侧追踪器经活值 lambda 读设置，无需额外推送。
        SettingsView.PauseInkToShapeChanged += () =>
        {
            _inkToShape.PauseSimilarityThreshold = _viewModel.Settings.PauseInkToShapeSensitivity / 100.0;
            PushPauseInkToShapeToBoard();
        };
        _inkToShape.PauseSimilarityThreshold = _viewModel.Settings.PauseInkToShapeSensitivity / 100.0;   // 启动即同步一次
        PushPauseInkToShapeToBoard();
        _viewModel.RequestScrollToPage = ScrollToPage;
        _viewModel.ShowTip = (msg, sev) => ShowFloatingTip(msg, sev);   // 密码弹窗等的浮动通知（显式两参 lambda，避免可选参数方法组转换问题）
        // 撤销回放（画板 MW_TimeMachine.ApplyHistoryToCanvas 逐行等价：UserInput/Clear 两类，
        // 直改条目 TargetStrokes——发生页的笔画集合实例；首尾设置/还原 CodeInput 门）
        _viewModel.InkTool.ApplyHistoryToCanvas = item =>
        {
            var prevCommitType = _currentCommitType;
            _currentCommitType = CommitReason.CodeInput;
            try
            {
                // 注意：Manipulation / DrawingAttributes 条目不设 TargetStrokes（按笔画反查页集合），
                // 判空只能在真正用 strokes 的三个分支内做，不能放在分支之前。
                var strokes = item.TargetStrokes;
                if (item.CommitType == TimeMachineHistoryType.UserInput)
                {
                    if (strokes == null)
                        return;
                    if (!item.StrokeHasBeenCleared)
                    {
                        foreach (var s in item.CurrentStroke)
                            if (!strokes.Contains(s)) strokes.Add(s);
                    }
                    else
                    {
                        foreach (var s in item.CurrentStroke)
                            if (strokes.Contains(s)) strokes.Remove(s);
                    }
                }
                else if (item.CommitType == TimeMachineHistoryType.Clear)
                {
                    if (strokes == null)
                        return;
                    if (!item.StrokeHasBeenCleared)
                    {
                        // 撤销面积擦：加回原笔（ReplacedStroke）、移除拆分（CurrentStroke）
                        if (item.CurrentStroke != null)
                            foreach (var s in item.CurrentStroke)
                                if (!strokes.Contains(s)) strokes.Add(s);
                        if (item.ReplacedStroke != null)
                            foreach (var s in item.ReplacedStroke)
                                if (strokes.Contains(s)) strokes.Remove(s);
                    }
                    else
                    {
                        // 重做面积擦：移除原笔、加回拆分
                        if (item.ReplacedStroke != null)
                            foreach (var s in item.ReplacedStroke)
                                if (!strokes.Contains(s)) strokes.Add(s);
                        if (item.CurrentStroke != null)
                            foreach (var s in item.CurrentStroke)
                                if (strokes.Contains(s)) strokes.Remove(s);
                    }
                }
                else if (item.CommitType == TimeMachineHistoryType.ShapeRecognition)
                {
                    if (strokes == null)
                        return;
                    // 墨迹纠正（画板 ApplyHistoryToCanvas 同名分支等价）：撤销=移除生成图形、加回手绘；重做反向
                    if (item.StrokeHasBeenCleared)
                    {
                        foreach (var s in item.CurrentStroke)
                            if (strokes.Contains(s)) strokes.Remove(s);
                        if (item.ReplacedStroke != null)
                            foreach (var s in item.ReplacedStroke)
                                if (!strokes.Contains(s)) strokes.Add(s);
                    }
                    else
                    {
                        foreach (var s in item.CurrentStroke)
                            if (!strokes.Contains(s)) strokes.Add(s);
                        if (item.ReplacedStroke != null)
                            foreach (var s in item.ReplacedStroke)
                                if (strokes.Contains(s)) strokes.Remove(s);
                    }
                }
                else if (item.CommitType == TimeMachineHistoryType.Manipulation)
                {
                    // 选择变换（画板 ApplyHistoryToCanvas Manipulation 分支等价）：撤销=回原始点集/粗细/图片、重做=变换后值。
                    // 条目不带 TargetStrokes，按笔画反查所属页集合（笔画只存在于一个页集合）
                    if (item.StylusPointDictionary != null)
                    {
                        foreach (var currentStroke in item.StylusPointDictionary)
                        {
                            var target = ResolveStrokeCollection(currentStroke.Key);
                            if (target == null || !target.Contains(currentStroke.Key))
                                continue;
                            currentStroke.Key.StylusPoints = item.StrokeHasBeenCleared
                                ? currentStroke.Value.Item1
                                : currentStroke.Value.Item2;
                        }
                    }
                    if (item.DrawingAttributes != null)
                    {
                        foreach (var currentStroke in item.DrawingAttributes)
                        {
                            var target = ResolveStrokeCollection(currentStroke.Key);
                            if (target == null || !target.Contains(currentStroke.Key))
                                continue;
                            currentStroke.Key.DrawingAttributes = item.StrokeHasBeenCleared
                                ? currentStroke.Value.Item1
                                : currentStroke.Value.Item2;
                        }
                    }
                    if (item.ImageTransforms != null)
                    {
                        foreach (var imagePair in item.ImageTransforms)
                        {
                            if (imagePair.Key is Image image && image.Parent is InkCanvas owner && _pageInkCanvases.Contains(owner))
                            {
                                InkCanvasImageHelper.ApplyImageSnapshot(image,
                                    item.StrokeHasBeenCleared ? imagePair.Value.Item1 : imagePair.Value.Item2);
                            }
                        }
                        if (_selectionInkCanvas != null)
                            updateBorderStrokeSelectionControlLocation();   // 图片变换回放后刷新选区手柄/工具栏
                    }
                }
                else if (item.CommitType == TimeMachineHistoryType.DrawingAttributes)
                {
                    // 粗细/改色（画板 ApplyHistoryToCanvas DrawingAttributes 分支等价）：撤销=旧属性、重做=新属性
                    foreach (var currentStroke in item.DrawingAttributes)
                    {
                        var target = ResolveStrokeCollection(currentStroke.Key);
                        if (target == null || !target.Contains(currentStroke.Key))
                            continue;
                        currentStroke.Key.DrawingAttributes = item.StrokeHasBeenCleared
                            ? currentStroke.Value.Item1
                            : currentStroke.Value.Item2;
                    }
                }
                else if (item.CommitType == TimeMachineHistoryType.Laser)
                {
                    // 激光笔迹消失批次：撤销（StrokeHasBeenCleared=false）=重新显示这一组并重新 1s+1s 淡出；重做（true）=立即移除
                    if (item.LaserStrokes == null || item.LaserStrokes.Count == 0)
                        return;
                    PageInkCanvas? laserCanvas = null;
                    foreach (var c in _pageInkCanvases)
                    {
                        if (c is PageInkCanvas pc && ReferenceEquals(pc.Strokes, strokes))
                        {
                            laserCanvas = pc;
                            break;
                        }
                    }
                    if (laserCanvas == null)
                        return;   // 页未加载（虚拟化）：无可见激光，跳过
                    laserCanvas.Controller.ReplayLaserStrokes(item.LaserStrokes, show: !item.StrokeHasBeenCleared);
                }
            }
            finally
            {
                _currentCommitType = prevCommitType;
            }
        };
        _viewModel.RequestScrollToOffset = offset =>
        {
            if (_pdfScrollViewer == null)
                return;
            // 同帧完成新布局再滚动：配合 VM 同步调用，避免宽度重建后异步恢复导致的位置跳变闪烁。
            _pdfScrollViewer.UpdateLayout();
            ScrollToOffsetClamped(_pdfScrollViewer, offset);
        };
        // 水平位置恢复：db 有 0..1 比例就恢复，没有（负值）则居中
        _viewModel.RequestRestoreHorizontal = ratio =>
        {
            if (_pdfScrollViewer is not { } sv)
                return;
            sv.UpdateLayout();
            double max = sv.ScrollableWidth;
            if (max <= 0.5)
                return;   // 页面适配视口宽度：内容由布局居中，无需滚动
            double target = ratio >= 0 ? Math.Clamp(ratio, 0, 1) * max : max / 2;
            sv.ScrollToHorizontalOffset(target);
        };
        // 首屏兜底：用真实滚动容器尺寸同步可见页，确保打开后位图请求一定被发起
        _viewModel.RequestVisiblePagesSync = () =>
        {
            if (_pdfScrollViewer is not { } sv) return;
            sv.UpdateLayout();
            _viewModel.UpdateVisiblePages(sv.VerticalOffset, sv.ViewportHeight);
        };
        // 墨迹持久化接线（回调每次执行时现取 InkStore，库切换后自动指向新库，无需重挂）
        _viewModel.DocumentClosing += FlushInkStore;
        _viewModel.DocumentOpened += RestoreInkData;
        _viewModel.RequestRestoreScroll = (offset, ratio, page) =>
        {
            if (_pdfScrollViewer is not { } sv) return;
            sv.UpdateLayout();
            double max = Math.Max(0, sv.ExtentHeight - sv.ViewportHeight);
            if (ratio >= 0 && max > 1)
                ScrollToOffsetClamped(sv, ratio * max);          // 优先比例：跨缩放/视口稳定
            else if (offset > 0 && offset <= max + 2)
                ScrollToOffsetClamped(sv, offset);               // 兼容旧记录（无比例）
            else
                ScrollToPage(page);                              // 最后按页码
        };
        Board.PersistSink = (slot, strokes) => _viewModel.InkStore?.SaveBoardSlot(slot, strokes);   // D2：同步序列化，引用直传
        Board.PersistImagesSink = (slot, data) => _viewModel.InkStore?.SaveBoardImages(slot, data);   // 画板插入图片（按槽位，data 为空=删除）
        Board.BoardSlotInserted = newCurrent => _viewModel.InkStore?.ShiftBoardSlots(newCurrent, +1);   // 中间加页库侧让位
        Board.BoardSlotDeleted = removed => _viewModel.InkStore?.DeleteBoardSlot(removed, removed + 1); // 删页库侧行删除+位移
        Board.InkChanged = () =>
        {
            if (_viewModel.InkStore != null)
            {
                _dirtyBoardInk = true;
                RestartInkSaveTimer();
            }
        };
        // 触摸手势（对齐 KillerPDF）：handledEventsToo=true——祖先/内建元素可能先标记 Manipulation
        // 事件已处理，普通订阅会被吞掉。ScrollViewer 内置触摸平移已关（PanningMode=None），
        // 平移/缩放/惯性全部在下面这套处理器里按手指数门控自行实现。
        PagesScrollViewer.AddHandler(ManipulationStartingEvent,
            new EventHandler<ManipulationStartingEventArgs>(PagesControl_ManipulationStarting), true);
        PagesScrollViewer.AddHandler(ManipulationDeltaEvent,
            new EventHandler<ManipulationDeltaEventArgs>(PagesControl_ManipulationDelta), true);
        PagesScrollViewer.AddHandler(ManipulationInertiaStartingEvent,
            new EventHandler<ManipulationInertiaStartingEventArgs>(PagesControl_ManipulationInertiaStarting), true);
        PagesScrollViewer.AddHandler(ManipulationCompletedEvent,
            new EventHandler<ManipulationCompletedEventArgs>(PagesControl_ManipulationCompleted), true);
        // 触摸计数（Preview 隧道必经外层视口，InkCanvas 捕获触摸时也能收到；handledEventsToo 防被吞）：
        // 非鼠标状态第二指落下 → 停墨进入双指手势，抬完所有指恢复。
        // 三个入口全挂祖先 ScrollViewer（与旧版一致）：页面内、页面外空白区都能收到。
        _pdfTouchDownHandler = new EventHandler<TouchEventArgs>(PdfView_PreviewTouchDown);
        _pdfTouchMoveHandler = new EventHandler<TouchEventArgs>(PdfView_PreviewTouchMove);
        _pdfTouchUpHandler = new EventHandler<TouchEventArgs>(PdfView_PreviewTouchUp);
        // 手写笔入口（同样挂页面画布）：Up 补提交擦除批次（TouchUp 不覆盖笔），Down 关闭上一手势的晚到提交窗口
        _pageStylusUpHandler = new StylusEventHandler(PageCanvas_StylusUp);
        _pageStylusDownHandler = new StylusDownEventHandler(PageCanvas_StylusDown);
        InitSmartEraserHandlers();
        InitEraserVisualHandlers();
        // 三个入口统一挂祖先 ScrollViewer：停墨释放触摸捕获后归属会变，只有祖先的隧道事件在任何归属下都能收到。
        PagesScrollViewer.AddHandler(UIElement.PreviewTouchDownEvent, _pdfTouchDownHandler, true);
        PagesScrollViewer.AddHandler(UIElement.PreviewTouchMoveEvent, _pdfTouchMoveHandler, true);
        PagesScrollViewer.AddHandler(UIElement.PreviewTouchUpEvent, _pdfTouchUpHandler, true);
        // 缩放（整层 ScaleTransform）变化时同步给墨迹工具：画笔粗细按 DisplayScale 抵消，保证"粗细"设几屏幕就是几。
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.DisplayScale))
            {
                _viewModel.InkTool.DisplayScale = _viewModel.DisplayScale;
                UpdateInkCursor();   // 光标直径 = 实际粗细 × DisplayScale，缩放/缩略图面板开合时实时跟随
                UpdateEraserShapes();   // 缩放变化时 EraserShape 页面坐标需反向补偿，保持屏幕擦除洞恒定
                RefreshTimePressureArmed();   // 时间笔锋针尖宽度按 DisplayScale 换算，缩放时同步
                _inkToShape.DisplayScale = _viewModel.DisplayScale;   // 墨迹纠正尺寸阈值随缩放换算
                if (_viewModel.InkTool.ActiveTool == InkToolMode.Select)
                    updateBorderStrokeSelectionControlLocation();   // 缩放变化 → 选区手柄按新比例重排（屏幕尺寸恒定）
            }
            else if (e.PropertyName == nameof(MainViewModel.IsSettingsVisible))
            {
                SlideOverlay(SettingsView, _viewModel.IsSettingsVisible);   // 设置页从右滑入/向左滑出（与画板同款）
            }
            else if (e.PropertyName == nameof(MainViewModel.IsOpeningPdf))
            {
                ApplyOpeningBackdrop();   // 加载页全透明：切换下方内容显隐以呈现纯云母
            }
            else if (e.PropertyName == nameof(MainViewModel.CurrentPage))
            {
                FollowThumbnailToCurrentPage();   // 显示层翻页/跳页后，缩略图列表跟随选中页
            }
        };
        _viewModel.InkTool.DisplayScale = _viewModel.DisplayScale;   // 初始同步
        _inkToShape.DisplayScale = _viewModel.DisplayScale;          // 墨迹纠正初始同步
        // 墨迹纠正全局开关：单一真源 = Data\Settings.json（AppSettings.IsInkToShapeEnabled）。
        // 画板墨迹面板的开关改动经事件回流到 VM，再经 ApplyInkToShapeEnabled 推回画板（同值赋值不回环）。
        Board.InkToShapeChanged += enabled =>
        {
            _viewModel.InkTool.IsInkToShapeEnabled = enabled;
            _viewModel.Settings.IsInkToShapeEnabled = enabled;
            SettingsService.Save(_viewModel.Settings);
        };
        ApplyInkToShapeEnabled(_viewModel.InkTool.IsInkToShapeEnabled);   // 启动即同步一次
        // 画板停顿纠正开关 → 回写主设置并推回画板（配置由 PushPauseInkToShapeToBoard 统一推送；
        // 启动回填走构造处已有的 PushPauseInkToShapeToBoard → ApplyPauseInkToShape 的 UI 镜像）
        Board.PauseInkToShapeChanged += enabled =>
        {
            _viewModel.Settings.IsPauseInkToShapeEnabled = enabled;
            SettingsService.Save(_viewModel.Settings);
            PushPauseInkToShapeToBoard();
        };
        // 打开/关闭文档（Pages 整体替换）时解除旧页 Strokes 订阅并清批处理
        _viewModel.PagesReset += Pages_CollectionChanged;
        // 切到橡皮的瞬间统一设置所有页面画布的 EraserShape，保证黑板擦指针首显正确。
        _viewModel.InkTool.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(InkToolViewModel.ActiveTool))
            {
                EndSmartEraser();   // 工具切换：先结束智能擦会话并恢复基础光标
                EndAllMultiEraser();   // 工具切换：结束多指书写 + 橡皮的手动多设备擦除
                ResetEraserVisual();   // 隐藏画布矢量橡皮视觉并清指针状态
                ExitTempMultiFingerMode();   // 工具切换：临时多指书写立即退出（清标志/停计时/恢复绑定）
                if (_viewModel.InkTool.ActiveTool == InkToolMode.Eraser)
                    UpdateEraserShapes();
                // 工具切换即提交未落账的擦除批次（笔擦除拿不到 TouchUp，避免批次跨工具/跨手势滞留后被回滚）
                ScheduleEraserBatchFlush();
                // 选择工具手势守卫（ICA BtnSelect_Click 语义）：选择模式关闭页面画布 Manipulation，防双指手势打架；
                // 切出时恢复 Manipulation 并清空选区/隐藏选择 UI（ICA 切工具即退出选择）
                if (_viewModel.InkTool.ActiveTool == InkToolMode.Select)
                {
                    foreach (var pageCanvas in _pageInkCanvases)
                        pageCanvas.IsManipulationEnabled = false;
                    // 页面外层的 ScrollViewer 也在做触摸 Manipulation：单指触摸会被它捕获，
                    // InkCanvas 内建套索拿不到输入（画板没有这层父级，所以画板正常）→ 选择期间一并关闭
                    PagesScrollViewer.IsManipulationEnabled = false;
                    SyncPageEditingModes();   // 进入选择也确定性同步（不依赖绑定时序）
                }
                else
                {
                    ClearPdfSelection();
                    // 与旧版一致：页面画布参与 Manipulation——双指落在画布上时在画布建立 ManipulationDevice，
                    // 停墨切 None 释放捕获后两指仍属同一手势 → Scale 可用、3% 锁存生效；ScrollViewer 同时开启，空白区也能手势。
                    foreach (var pageCanvas in _pageInkCanvases)
                        pageCanvas.IsManipulationEnabled = true;
                    PagesScrollViewer.IsManipulationEnabled = true;
                    SyncPageEditingModes();   // 退出选择确定性离开 Select（不依赖绑定时序）
                }
            }
            else if (e.PropertyName == nameof(InkToolViewModel.EraserSize))
            {
                UpdateEraserShapes();   // 仅 PDF 侧橡皮形状（画板橡皮粗细由画板自行维护）
            }
            // 选形状/退出形状时确定性同步所有页面画布 EditingMode（不依赖绑定时序，防个别页脱钩残留）
            else if (e.PropertyName == nameof(InkToolViewModel.ShapeDrawMode))
            {
                ExitTempMultiFingerMode();   // 形状模式切换：临时多指书写立即退出
                SyncPageEditingModes();
                bool inShape = _viewModel.InkTool.ShapeDrawMode != 0;
                // 形状手绘依赖画布自身的 TouchMove/PreviewTouchUp：画布接管 Manipulation，
                // 触摸源才保持在画布上（否则被 ScrollViewer 的 ManipulationDevice 捕获，移动/抬指事件不再经过画布）
                foreach (var pageCanvas in _pageInkCanvases)
                    pageCanvas.IsManipulationEnabled = inShape;
                PagesScrollViewer.IsManipulationEnabled = true;   // 画布未命中处仍可滚动
                ResetShapeInputState();                           // 切形状/退出形状：清残留输入门控
            }
            // 墨迹纠正全局开关：PDF 引擎 + 画板墨迹面板镜像（画板开关改动也经此路径回流）
            else if (e.PropertyName == nameof(InkToolViewModel.IsInkToShapeEnabled))
                ApplyInkToShapeEnabled(_viewModel.InkTool.IsInkToShapeEnabled);
            // 擦除模式变更（面积擦/墨迹擦）兜底同步 EraserShape：PDF Pivot 已"先形状后模式"预设（幂等）
            else if (e.PropertyName == nameof(InkToolViewModel.EditingMode))
            {
                EndSmartEraser();   // 橡皮模式切换：结束旧会话
                EndAllMultiEraser();   // 橡皮模式切换：多指橡皮按新模式的设备会话重新建立
                ResetEraserVisual();
                UpdateEraserShapes();
                // 确定性同步页面画布 EditingMode（不依赖绑定时序/完整性：个别页绑定被摘后脱钩时也能立即生效）
                SyncPageEditingModes();
            }
            else if (e.PropertyName == nameof(InkToolViewModel.IsMultiFingerInk))
                EndAllMultiEraser();   // 多指书写开关变化：结束多指橡皮（改为走原生命名管线的模式）
            // 工具切换 / 橡皮粗细 / 画笔粗细 / 画笔光标开关（ShowPenCursor 变更会通知 ForceCursor）变化时刷新自定义光标。
            UpdateInkCursor();
            RefreshTimePressureArmed();   // 笔锋样式/工具/颜色变化时重算时间笔锋武装状态
        };
        // 最小化/恢复：StateChanged 必定触发（IsVisibleChanged 对最小化不可靠）。
        // 最小化时暂停渲染/释放定时器；恢复前台用多帧 Opacity 遮罩：让 WPF 渲染目标重建
        // 与全部位图纹理重传发生在不可见帧，随后一次完整显示，掩盖"所有 PDF 位图闪白"。
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                _wasHidden = true;
                _viewModel.OnWindowVisibilityChanged(false);
            }
            else if (_wasHidden)
            {
                _wasHidden = false;
                BeginRestoreMask();
                _viewModel.OnWindowVisibilityChanged(true);
            }
        };
        // 画板（移植 ICA）：入口在墨迹浮动栏最右侧，画板内"退出"按钮请求退出
        InkBar.BoardRequested += (_, _) => SetBoardMode(true);
        Board.ExitRequested += (_, _) => SetBoardMode(false);
        // 设置页首次布局预热（NavigationView 模板化代价大，避免第一次打开设置滑入动画被吃掉）
        Loaded += (_, _) => WarmUpSettingsView();
        // 关联双击启动：构造期（窗口显示前）先立起加载页，首帧直接呈现"正在打开"，
        // 欢迎空态页（HasPdf=false 可见）不露出一帧；OpenPdfFile 内同值重设幂等。
        if (App.StartupFilePath != null)
            _viewModel.IsOpeningPdf = true;
        // 启动参数带入的 PDF：等首帧布局完成（ViewportWidth 已知，宽度适配才准）再打开；
        // 先摘路径保证只消费一次（Loaded 可能因可见性变化再次触发）
        Loaded += (_, _) =>
        {
            var path = App.StartupFilePath;
            App.StartupFilePath = null;
            if (path != null)
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded,
                    new Action(() => _ = _viewModel.OpenPdfFile(path)));
        };
        // 应用更新启动流程（仅一次）：标记自清理 → 状态初始化 → 自动检查并下载 → 更新后首启弹更新日志
        Loaded += (_, _) =>
        {
            if (_updateStartupDone)
                return;
            _updateStartupDone = true;
            RunUpdateStartup();
        };
        // 启动自动清理超期墨迹数据（仅一次）：窗口出现后转后台线程执行，不阻塞启动
        Loaded += (_, _) =>
        {
            if (_cleanStartupDone)
                return;
            _cleanStartupDone = true;
            StartAutoCleanInkBackground();
        };
    }

    private bool _cleanStartupDone;   // 启动清理只跑一次（Loaded 可能因可见性变化再次触发）

    /// <summary>启动自动清理超期墨迹数据（"数据存储"设置，开关关则跳过）：
    /// 窗口出现后在后台线程执行，不阻塞启动；明细日志由 CleanExpired 内部
    /// [自动删除墨迹数据] 输出，此处异常记 error.log。</summary>
    private void StartAutoCleanInkBackground()
    {
        _ = Task.Run(() =>
        {
            try
            {
                var s = SettingsService.Load();
                if (s.IsAutoCleanInk)
                    InkStoreService.CleanExpired(s.AutoCleanInkDays);
            }
            catch (Exception ex)
            {
                App.Log("Startup.CleanInk", ex);
            }
        });
    }

    private bool _updateStartupDone;   // 更新启动流程只跑一次（Loaded 可能因可见性变化再次触发）

    /// <summary>加载页全透明呈现纯云母：打开 PDF 期间把下方内容（阅读区/缩略图/欢迎页、墨迹栏、
    /// 选择工具栏）Opacity 置 0——用 Opacity 不动布局，避免 SizeChanged 重排与空白帧问题；
    /// 顶栏由 IsToolbarVisible（已加 !IsOpeningPdf）负责。恢复时原样显示。</summary>
    private void ApplyOpeningBackdrop()
    {
        double o = _viewModel.IsOpeningPdf ? 0 : 1;
        ContentAreaGrid.Opacity = o;
        InkBar.Opacity = o;
        BorderStrokeSelectionControl.Opacity = o;
    }

    /// <summary>启动更新流程：清理已装完的下载标记 → 初始化状态机 → 开启自动检查时后台检查并下载
    /// （失败静默记日志，仅手动检查弹通知）→ 更新完成后首次启动弹更新日志。</summary>
    private void RunUpdateStartup()
    {
        var s = _viewModel.Settings;
        UpdateService.CleanupInstalledMarker(s);
        UpdateService.Initialize(s);
        ConsoleLog.Write("应用更新", $"启动流程: 自动检查={s.IsAutoCheckUpdate}, 初始状态={UpdateService.State}");
        if (s.IsAutoCheckUpdate)
            _ = UpdateService.RunCheckAndDownloadAsync(s, manual: false, ShowFloatingTip);
        _ = ShowChangelogAfterUpdateAsync(s);
    }

    /// <summary>更新完成后首次启动：首次使用（设置文件不存在）不弹直接记为已展示；
    /// 其余情况当前版本与已展示日志版本不同且存在对应 Release 时，
    /// 拉取正文（Markdown）用 iuwm ContentDialog + Sage.MarkdownRenderer 展示并记为已展示；
    /// WebView2 不可用时回退纯文本；无匹配 Release（Dev 版）/网络失败静默记日志。</summary>
    private async Task ShowChangelogAfterUpdateAsync(Models.AppSettings s)
    {
        var current = UpdateService.CurrentVersion;
        ConsoleLog.Write("应用更新", $"更新日志: 当前={current}, 已展示={s.ShownChangelogVersion}");
        if (!SettingsService.LoadedFromFile)
        {
            // 首次使用（非更新后）：不弹，直接记为已展示
            ConsoleLog.Write("应用更新", $"更新日志: 首次使用, 不弹, 版本={current}");
            s.ShownChangelogVersion = current;
            SettingsService.Save(s);
            return;
        }
        if (s.ShownChangelogVersion == current)
            return;
        try
        {
            var notes = await UpdateService.GetReleaseNotesAsync(s, current);
            if (notes == null)
            {
                ConsoleLog.Write("应用更新", "更新日志: 无对应Release, 不弹");
                return;   // 当前版本无对应 Release：不弹
            }
            ConsoleLog.Write("应用更新", $"更新日志: 弹出, 版本={current}");
            var text = string.IsNullOrWhiteSpace(notes) ? "当前版本只有滚木日志😁" : notes.Trim();
            object content;
            ChangelogMarkdownView? view = null;
            try
            {
                view = await ChangelogMarkdownView.CreateAsync(480, 420);
                await view.ShowMarkdownAsync(text);
                content = view.Host;
            }
            catch (Exception ex)
            {
                App.Log("Update.MarkdownView", ex);
                content = ChangelogMarkdownView.CreatePlainTextFallback(
                    text + "\n\n（Markdown 渲染不可用，已回退纯文本）");
            }
            var dialog = new iNKORE.UI.WPF.Modern.Controls.ContentDialog
            {
                Title = "更新日志",
                Content = content,
                CloseButtonText = "关闭",
                Owner = this,
            };
            if (view != null)
                dialog.Closed += (_, _) => view.Dispose();
            // 关闭按钮用强调样式（与设置页「查看更新日志」弹窗一致）
            dialog.SetResourceReference(iNKORE.UI.WPF.Modern.Controls.ContentDialog.CloseButtonStyleProperty,
                iNKORE.UI.WPF.Modern.ThemeKeys.AccentButtonStyleKey);
            await dialog.ShowAsync();

            s.ShownChangelogVersion = current;
            SettingsService.Save(s);
        }
        catch (Exception ex)
        {
            App.Log("Update.Changelog", ex);   // 失败不弹，下次启动重试
        }
    }

    // ══════════ 画板模式（移植 Ink-Canvas-Artistry 4.9.4）══════════

    private bool _isBoardMode;

    // ══════════ 墨迹栏布局设置（v0.13 移植 ICA：缩放/边距/背景色）══════════

    /// <summary>按设置应用 PDF 墨迹栏与黑板墨迹栏布局：Margin（右/底边距）+ ScaleTransform（缩放）+ 背景色/透明度。</summary>
    private void ApplyBarLayouts()
    {
        var s = _viewModel.Settings;
        InkBar.ViewboxFloatingBarScaleTransform.ScaleX = s.FloatingBarScale;
        InkBar.ViewboxFloatingBarScaleTransform.ScaleY = s.FloatingBarScale;
        InkBar.ApplyPlacement(s.FloatingBarPosition, s.FloatingBarRightMargin, s.FloatingBarBottomMargin);
        InkBar.ApplyBarBackground(s.IsColorfulViewboxFloatingBar, s.FloatingBarOpacity);
        Board.ApplyBoardBarLayout(s.BlackboardBarScale, s.BlackboardBarBottomMargin, s.BlackboardBarOpacity);
    }

    /// <summary>进入/退出画板：BoardView 顶到标题栏覆盖全窗口（墨迹栏被覆盖不可见），滑入/滑出动画。
    /// 退出时存档/清屏（ExitBoard）延后到滑出后执行，避免重活抢动画帧。</summary>
    private void SetBoardMode(bool enter)
    {
        if (_isBoardMode == enter) return;
        _isBoardMode = enter;
        if (enter)
        {
            Board.EnterBoard();
            SlideOverlay(Board, true);
        }
        else
        {
            // 滑出动画播完后再收黑板底/存档（ExitBoard 会收起 GridBackgroundCover，
            // 提前执行会导致滑出过程中黑板背景消失透出 PDF）
            SlideOverlay(Board, false, completed: Board.ExitBoard);
        }
    }

    /// <summary>整页覆盖层滑入/滑出：进入从右往左（width→0），退出从右往左（0→-width，向左滑出屏幕）。
    /// 宽度用窗口 ActualWidth 兜底——覆盖层初始 Collapsed 从未布局时 ActualWidth=0，
    /// 会导致 from=to=0 动画无效（画板"没动画"的根因）。200ms CircleEase，Fluent 滑入规范。
    /// 滑入前先 UpdateLayout 强制完成首次布局/模板化（NavigationView 等重活），否则会吃掉动画帧导致首开无动画。</summary>
    private void SlideOverlay(FrameworkElement overlay, bool slideIn, Action? completed = null)
    {
        double width = overlay.ActualWidth;
        if (width < 1)
            width = ActualWidth;                     // 未布局过（Collapsed）：用窗口宽度兜底
        double from = slideIn ? width : 0;
        double to = slideIn ? 0 : -width;            // 退出：从右往左（向左滑出屏幕）
        var tt = new TranslateTransform(from, 0);
        overlay.RenderTransform = tt;
        overlay.Visibility = Visibility.Visible;
        if (slideIn && overlay.ActualWidth < 1)
            overlay.UpdateLayout();                  // 首次显示：同步完成布局/模板化，重活不落在动画帧里
        var anim = new System.Windows.Media.Animation.DoubleAnimation(from, to, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CircleEase { EasingMode = EasingMode.EaseOut }
        };
        anim.Completed += (_, _) =>
        {
            if (!slideIn)
                overlay.Visibility = Visibility.Collapsed;
            overlay.RenderTransform = null;
            completed?.Invoke();                     // 动画播完再执行收尾（如 ExitBoard）
        };
        tt.BeginAnimation(TranslateTransform.XProperty, anim);
    }

    /// <summary>启动预热：设置页首次布局（NavigationView 模板化等）代价大，提前在隐藏态做一次，
    /// 保证第一次打开设置也有完整滑入动画（启动 Loaded 时执行一次）。</summary>
    private void WarmUpSettingsView()
    {
        if (SettingsView.Visibility == Visibility.Visible)
            return;
        double opacity = SettingsView.Opacity;
        SettingsView.Opacity = 0;
        SettingsView.Visibility = Visibility.Visible;
        SettingsView.UpdateLayout();                 // 强制完成测量/排列/模板化
        SettingsView.Visibility = Visibility.Collapsed;
        SettingsView.Opacity = opacity;
        SettingsView.RenderTransform = null;
    }

    /// <summary>恢复前台的多帧 Opacity 遮罩：Opacity=0 保持约 N 帧（渲染目标重建+位图纹理重传完成），再恢复为 1。</summary>
    private void BeginRestoreMask()
    {
        ClearRestoreMask();          // 上一次遮罩若未结束（例如快速二次最小化），先清理旧订阅
        Opacity = 0;
        // 非虚拟化 StackPanel 全量重测在不可见帧同步完成，避免遮罩提前抬起露出抖动帧。
        UpdateLayout();
        int frames = 0;
        _restoreFrameHandler = (_, _) =>
        {
            frames++;
            if (frames >= RestoreMaskFrames)
                EndRestoreMask(this, EventArgs.Empty);
        };
        CompositionTarget.Rendering += _restoreFrameHandler;

        // 兜底：若渲染帧事件迟迟未触发（渲染线程异常等），到时强制恢复可见，避免窗口卡透明。
        _restoreMaskTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(RestoreMaskTimeoutMs) };
        _restoreMaskTimer.Tick += EndRestoreMask;
        _restoreMaskTimer.Start();
    }

    private void EndRestoreMask(object? sender, EventArgs e)
    {
        ClearRestoreMask();
        Opacity = 1;
    }

    private void ClearRestoreMask()
    {
        if (_restoreFrameHandler != null)
        {
            CompositionTarget.Rendering -= _restoreFrameHandler;
            _restoreFrameHandler = null;
        }
        if (_restoreMaskTimer != null)
        {
            _restoreMaskTimer.Stop();
            _restoreMaskTimer.Tick -= EndRestoreMask;
            _restoreMaskTimer = null;
        }
    }

    /// <summary>跳页：模型前缀和给出的偏移即准确值（页槽高度固定、块高精确，不依赖容器是否已实例化）。</summary>
    private void ScrollToPage(int page1Based)
    {
        var sv = _pdfScrollViewer;
        if (sv == null || _viewModel.Pages.Count == 0)
            return;

        int target = Math.Clamp(page1Based, 1, _viewModel.TotalPages);
        int targetIndex = target - 1;

        // 跳页落位比页顶再上移一个页间距：上方保留页间距留白，页面不贴视口顶
        ScrollToOffsetClamped(sv, _viewModel.GetPageJumpOffset(targetIndex));

        Dispatcher.BeginInvoke(() =>
        {
            sv.UpdateLayout();
            // 布局后偏移可能被滚动范围夹紧（最后一页较矮）：再对齐一次模型偏移
            double expected = _viewModel.GetPageJumpOffset(targetIndex);
            if (Math.Abs(sv.VerticalOffset - expected) > 1)
                ScrollToOffsetClamped(sv, expected);

            if (_viewModel.CurrentPage != target)
                App.Log("ScrollToPage",
                    new Exception($"expected p{target}, got p{_viewModel.CurrentPage}, offset={sv.VerticalOffset:F2}"));
        }, DispatcherPriority.Loaded);
    }

    /// <summary>滚动到指定偏移，限制在可滚动范围内（最后一页较矮时可精确页顶对齐）。</summary>
    private static void ScrollToOffsetClamped(ScrollViewer sv, double offset)
    {
        double max = sv.ScrollableHeight;
        sv.ScrollToVerticalOffset(Math.Clamp(offset, 0, max));
    }

    /// <summary>缩略图面板出现时整个白色容器（背景+边框+列表）从左向右 150ms EaseOut 由快到慢滑入
    /// （列宽一步到位，避免动画列宽连续触发 ReloadPages 卡顿）。
    /// 延迟到布局完成后取实际宽度：IsVisibleChanged 触发时面板尚未布局，ActualWidth 仍为 0。</summary>
    private void ThumbnailPanel_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not Grid || e.NewValue is not true || ThumbnailPanelHost == null)
            return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            double w = ThumbnailPanelHost.ActualWidth;
            if (w <= 0)
                return;
            var tt = new TranslateTransform(-w, 0);
            ThumbnailPanelHost.RenderTransform = tt;
            var a = new DoubleAnimation(-w, 0, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = new CircleEase { EasingMode = EasingMode.EaseOut }   // 由快到慢（与菜单滑入同款）
            };
            a.Completed += (_, _) => ThumbnailPanelHost.RenderTransform = null;
            tt.BeginAnimation(TranslateTransform.XProperty, a);
        }));
    }

    /// <summary>缩略图开关：打开走 IsThumbnailPanelVisible（滑入由 ThumbnailPanel_IsVisibleChanged 播）；
    /// 关闭先播 150ms EaseIn 滑出再置 false（绑定即时折叠，无法在折叠后动画）；
    /// 滑出中再点 = 中止滑出恢复可见（对齐弹出菜单 AbortFlyOut 语义）。</summary>
    private void ThumbnailPanelToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_thumbnailClosing)
        {
            // 中止滑出：移除动画时钟（Completed 不再触发）、清 Transform，面板保持可见
            (ThumbnailPanelHost.RenderTransform as TranslateTransform)?.BeginAnimation(TranslateTransform.XProperty, null);
            ThumbnailPanelHost.RenderTransform = null;
            _thumbnailClosing = false;
            return;
        }
        if (!_viewModel.IsThumbnailPanelVisible)
        {
            _viewModel.IsThumbnailPanelVisible = true;   // 打开：滑入动画由 IsVisibleChanged 处理
            return;
        }
        ThumbnailPanelSlideOut();
    }

    /// <summary>缩略图面板滑出：从当前位置 150ms CircleEase EaseIn（由慢到快）滑到左侧栏外，
    /// Completed 后才置 IsThumbnailPanelVisible=false（外层 Grid 随即折叠，ClipToBounds 裁剪）。</summary>
    private void ThumbnailPanelSlideOut()
    {
        double w = ThumbnailPanelHost.ActualWidth;
        if (w <= 0)
        {
            _viewModel.IsThumbnailPanelVisible = false;   // 未布局：直接关
            return;
        }
        // 起点 = 当前位置（滑入未播完即关：取动画当前值；否则 0）
        double from;
        TranslateTransform tt;
        if (ThumbnailPanelHost.RenderTransform is TranslateTransform existing)
        {
            tt = existing;
            from = existing.X;
        }
        else
        {
            tt = new TranslateTransform();
            from = 0;
        }
        tt.BeginAnimation(TranslateTransform.XProperty, null);   // 清掉残留滑入时钟，防两条动画打架
        ThumbnailPanelHost.RenderTransform = tt;

        var a = new DoubleAnimation(from, -w, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CircleEase { EasingMode = EasingMode.EaseIn }   // 由慢到快（与菜单滑出同款）
        };
        a.Completed += (_, _) =>
        {
            _thumbnailClosing = false;
            ThumbnailPanelHost.RenderTransform = null;
            _viewModel.IsThumbnailPanelVisible = false;   // 动画播完才真正隐藏
        };
        _thumbnailClosing = true;
        tt.BeginAnimation(TranslateTransform.XProperty, a);
    }

    /// <summary>按实际尺寸裁剪缩略图外框为圆角（Border 的 CornerRadius 不裁剪子元素）。</summary>
    private void ThumbnailFrame_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is Border b && b.ActualWidth > 0 && b.ActualHeight > 0)
            b.Clip = new RectangleGeometry(new Rect(0, 0, b.ActualWidth, b.ActualHeight), 6, 6);
    }

    /// <summary>缩略图面板加载后查找内部 ScrollViewer，用于缩略图懒加载。</summary>
    private void ThumbnailList_Loaded(object sender, RoutedEventArgs e)
    {
        if (_thumbScrollViewer != null)
            _thumbScrollViewer.ScrollChanged -= ThumbnailScrollViewer_ScrollChanged;

        _thumbScrollViewer = FindVisualChildren<ScrollViewer>(ThumbnailList).FirstOrDefault();
        if (_thumbScrollViewer != null)
        {
            _thumbScrollViewer.ScrollChanged += ThumbnailScrollViewer_ScrollChanged;
            _viewModel.UpdateVisibleThumbnails(_thumbScrollViewer.VerticalOffset, _thumbScrollViewer.ViewportHeight, _thumbScrollViewer.ExtentHeight);
        }
    }

    /// <summary>缩略图面板变为可见时刷新一次（延迟到 Background：展开瞬间布局未完成，ViewportHeight 为 0 会被跳过），
    /// 并自动滚动缩略图列表到当前页（标记置位；ViewportHeight 未就绪则留待 SizeChanged 消费）。</summary>
    private void ThumbnailList_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true || _thumbScrollViewer == null)
            return;
        _pendingThumbnailScrollToCurrent = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _viewModel.UpdateVisibleThumbnails(_thumbScrollViewer.VerticalOffset, _thumbScrollViewer.ViewportHeight, _thumbScrollViewer.ExtentHeight);
            if (_pendingThumbnailScrollToCurrent && _thumbScrollViewer.ViewportHeight > 0)
                ScrollThumbnailsToCurrentPage();
        }));
    }

    /// <summary>面板展开布局完成后：消费待处理标记，滚动缩略图到当前页并加载可见缩略图
    /// （窗口缩放时标记已清，不会反复滚动）。</summary>
    private void ThumbnailList_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_thumbScrollViewer == null)
            return;
        if (_pendingThumbnailScrollToCurrent && _thumbScrollViewer.ViewportHeight > 0)
            ScrollThumbnailsToCurrentPage();
        _viewModel.UpdateVisibleThumbnails(_thumbScrollViewer.VerticalOffset, _thumbScrollViewer.ViewportHeight, _thumbScrollViewer.ExtentHeight);
    }

    /// <summary>面板展开后滚动缩略图列表到当前页（虚拟化列表下用 ScrollIntoView，BringIndexIntoView 按需生成容器）。</summary>
    private void ScrollThumbnailsToCurrentPage()
    {
        _pendingThumbnailScrollToCurrent = false;
        var thumbs = _viewModel.Thumbnails;
        int index = _viewModel.CurrentPage - 1;
        if (thumbs.Count == 0 || index < 0 || index >= thumbs.Count)
            return;
        ThumbnailList.ScrollIntoView(thumbs[index]);
    }

    /// <summary>当前页变化时让缩略图列表跟随：仅当选中缩略图完全离开可视区才最小幅度滚入，
    /// 避免主视图连续滚动高频触发时与用户手动浏览缩略图互相拉扯；面板收起时跳过
    /// （打开面板由 IsVisibleChanged 的 pending 机制定位到当前页）。</summary>
    private void FollowThumbnailToCurrentPage()
    {
        if (!_viewModel.IsThumbnailPanelVisible || _thumbScrollViewer == null || _thumbScrollViewer.ViewportHeight <= 0)
            return;
        var thumbs = _viewModel.Thumbnails;
        int index = _viewModel.CurrentPage - 1;
        if (thumbs.Count == 0 || index < 0 || index >= thumbs.Count)
            return;

        // 容器未实现化 = 必不在可视区；已实现则求相对坐标判断是否完全可见
        if (ThumbnailList.ItemContainerGenerator.ContainerFromItem(thumbs[index]) is FrameworkElement container)
        {
            var top = container.TransformToAncestor(_thumbScrollViewer).Transform(new Point(0, 0)).Y;
            if (top >= 0 && top + container.ActualHeight <= _thumbScrollViewer.ViewportHeight)
                return;   // 选中缩略图仍可见：不滚动，保留用户当前浏览位置
        }
        ThumbnailList.ScrollIntoView(thumbs[index]);
    }

    /// <summary>缩略图滚动时加载可见缩略图。</summary>
    private void ThumbnailScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_thumbScrollViewer == null)
            return;

        _viewModel.UpdateVisibleThumbnails(_thumbScrollViewer.VerticalOffset, _thumbScrollViewer.ViewportHeight, _thumbScrollViewer.ExtentHeight);
    }

    /// <summary>点击缩略图跳页。</summary>
    private void Thumbnail_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.DataContext is ThumbnailModel thumb)
            _viewModel.GoToPage(thumb.PageIndex + 1);
    }

    private void PageNumberBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _viewModel.CommitPageNumber();
            Keyboard.ClearFocus();   // 提交后移除焦点，避免再次触发 LostFocus 重复提交
        }
    }

    private void PageNumberBox_LostFocus(object sender, RoutedEventArgs e)
    {
        // 文本已等于当前页（滚动时由 SyncPageNumberText 同步）说明用户没改页码：
        // 失焦不提交，否则点击页面墨迹等普通操作会把视图弹回当前页顶部。
        if (int.TryParse(_viewModel.PageNumberText, out int page) && page == _viewModel.CurrentPage)
            return;
        _viewModel.CommitPageNumber();
    }

    /// <summary>单击页码框：光标直接定位到文本最右侧（不按点击位置定位，每次单击均生效）。</summary>
    private void PageNumberBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBox tb)
            return;
        if (!tb.IsKeyboardFocused)
            tb.Focus();
        e.Handled = true;                          // 阻止默认命中测试定位光标
        tb.CaretIndex = tb.Text?.Length ?? 0;      // 光标放到文本末尾
    }

    /// <summary>触摸手势开始：平移/缩放/惯性全部由本类接管（ScrollViewer PanningMode=None），
    /// 是否可用由 IsPdfGestureAllowed 按「工具模式 × 手指数 × 多指书写」门控。</summary>
    private void PagesControl_ManipulationStarting(object? sender, ManipulationStartingEventArgs e)
    {
        _isTouchZooming = false;
        _touchGesture = TouchGestureKind.Undecided;   // 每次手势重新判定 pan/zoom（改动A）
        _pdfPanAllowed = false;                       // 新一笔手势：未接管过平移前不得惯性
        e.ManipulationContainer = PagesScrollViewer;
        e.Mode = ManipulationModes.TranslateX | ManipulationModes.TranslateY | ManipulationModes.Scale;
    }

    /// <summary>平移 + 双指缩放，统一补偿公式 offset' = (offset + v − t) × ratio − v
    /// （v = 当前多指质心，t = 本帧质心平移量，ratio = 本帧缩放倍率，纯平移时 = 1）：
    /// ratio=1 化简为 offset−t（内容跟手），t=0 化简为以 v 为中心缩放，且纯平移帧质心跳变在式中自然抵消。
    /// 手势类型按累计量锁存（改动A）：只决定本帧是否缩放、抬指后是否允许惯性；平移不再交给 ScrollViewer。</summary>
    private void PagesControl_ManipulationDelta(object? sender, ManipulationDeltaEventArgs e)
    {
        // 有页面选区遮罩可见时双指让位给选区变换（ICA 选择语义：双指=移动/旋转/缩放选区），不触发捏合缩放
        if (IsAnySelectionCoverVisible)
            return;

        // 惯性阶段（手指已全抬，InertiaStarting 未被掐才会有）：只按甩动位移滚动，不进门/不取质心/不缩放
        if (e.IsInertial)
        {
            var inertiaSv = _pdfScrollViewer;
            if (inertiaSv == null)
                return;
            e.Handled = true;
            System.Windows.Vector inertiaT = e.DeltaManipulation.Translation;
            PagesScrollViewer.ScrollToHorizontalOffset(PagesScrollViewer.HorizontalOffset - inertiaT.X);
            inertiaSv.ScrollToVerticalOffset(inertiaSv.VerticalOffset - inertiaT.Y);
            return;
        }

        // 加/抬指的那一帧不应用任何平移/缩放：换指瞬间质心与平移量会突变，应用即视图突跳（跳左上角的直接防线）
        if (_pdfTouchSetChanged)
        {
            _pdfTouchSetChanged = false;
            return;
        }

        // 手指数/多指书写门：批注模式单指、多指书写开启时整帧不介入（内置平移已关 → 墨迹照常，页面不动）
        if (!IsPdfGestureAllowed)
            return;

        // 手势锁存判定（累计量，非单帧增量）
        if (_touchGesture == TouchGestureKind.Undecided)
        {
            double cumScale = e.CumulativeManipulation.Scale.X;
            System.Windows.Vector cumTranslation = e.CumulativeManipulation.Translation;
            if (Math.Abs(cumScale - 1.0) >= 0.03)
                _touchGesture = TouchGestureKind.Zoom;
            else if (cumTranslation.Length >= 20)
                _touchGesture = TouchGestureKind.Pan;
            // 未决：不缩放（ratio=1），但平移照常由本类应用
        }

        var sv = _pdfScrollViewer;
        if (sv == null)
        {
            if (_touchGesture == TouchGestureKind.Zoom)
                _viewModel.ZoomBy(e.DeltaManipulation.Scale.X);   // 无 ScrollViewer：只改缩放，不平移
            return;
        }

        System.Windows.Vector t = e.DeltaManipulation.Translation;
        double oldOffsetX = PagesScrollViewer.HorizontalOffset;   // 布局未变时读取（ZoomBy 只改 ZoomLevel，不动 offset）
        double oldOffsetY = sv.VerticalOffset;

        double ratio = 1.0;
        if (_touchGesture == TouchGestureKind.Zoom)
        {
            double scale = e.DeltaManipulation.Scale.X;
            if (Math.Abs(scale - 1.0) > 0.005)
            {
                _isTouchZooming = true;
                double oldZoom = _viewModel.ZoomLevel;
                // 已在 clamp 边界（ZoomLevel 未变化）：ratio 保持 1，只平移不缩放，避免无效重排。
                if (_viewModel.ZoomBy(scale))
                    ratio = _viewModel.ZoomLevel / oldZoom;
            }
        }

        _pdfPanAllowed = true;   // 本手势已由本类接管平移 → 抬指后可走甩动惯性
        e.Handled = true;

        // 锚点 = 当前实时多指质心（跟踪缺失时回退 WPF 手势起点）；ratio=1 时 v 在式中约掉，平移不受锚点影响。
        // 坐标语义 = 外层视口（ManipulationContainer），与纵向滚动容器的视口顶部对齐
        System.Windows.Point pos = CurrentTouchCentroid() ?? e.ManipulationOrigin;

        if (ratio != 1.0)
            sv.UpdateLayout();   // 只有缩放才需要先跑布局（沿用同帧防闪思路）
        PagesScrollViewer.ScrollToHorizontalOffset((oldOffsetX + pos.X - t.X) * ratio - pos.X);
        sv.ScrollToVerticalOffset((oldOffsetY + pos.Y - t.Y) * ratio - pos.Y);
    }

    /// <summary>惯性起点：缩放手势、或本手势未接管过平移（批注模式单指等）一律无惯性；
    /// 平移手势给定甩动减速度，惯性阶段的滚动由 PagesControl_ManipulationDelta 的 IsInertial 分支落地
    /// （WPF 惯性位移走 ManipulationDelta(IsInertial=true)，无独立事件）。</summary>
    private void PagesControl_ManipulationInertiaStarting(object? sender, ManipulationInertiaStartingEventArgs e)
    {
        if (_touchGesture == TouchGestureKind.Zoom || _isTouchZooming || !_pdfPanAllowed)
        {
            e.Handled = true;
            return;
        }
        if (e.TranslationBehavior != null)
            e.TranslationBehavior.DesiredDeceleration = PanInertiaDeceleration;
    }

    private void PagesControl_ManipulationCompleted(object? sender, ManipulationCompletedEventArgs e)
    {
        _isTouchZooming = false;
        _touchGesture = TouchGestureKind.Undecided;
        _pdfPanAllowed = false;
    }

    // ══════════ 双指手势：触摸计数 + 非鼠标状态墨迹抑制（改动B）══════════

    /// <summary>是否允许本帧 PDF 触摸手势（平移/缩放）：鼠标模式（非 IsInkMode）任何手指数都允许——它就是用来移动页面的；
    /// 批注模式（笔/橡皮/选择/形状）要求 ≥2 指且「多指书写」未开——单指必须留给书写/擦除/选择。
    /// 手指数与停墨逻辑同源（_pdfActiveTouchIds，IsPalmTouch 手掌不计入）。</summary>
    private bool IsPdfGestureAllowed =>
        !_viewModel.InkTool.IsInkMode
        || (!(_viewModel.InkTool.IsMultiFingerInk || _pdfTempMultiFinger) && _pdfActiveTouchIds.Count >= 2);

    /// <summary>临时多指书写的触发门（仅画笔书写工具、非形状手绘、无选区遮罩）。</summary>
    private bool IsTempMultiFingerTrigger =>
        _viewModel.InkTool.ActiveTool == InkToolMode.Pen
        && _viewModel.InkTool.ShapeDrawMode == 0
        && !IsAnySelectionCoverVisible;

    /// <summary>剔除已失活的触摸设备（抬指/系统手势丢失时 TouchUp 不会到达）：
    /// 残留的设备会让单指被当成双指（透传平移、陈旧点参与捏合），并让抑制状态永远无法解除。</summary>
    private void PurgeInactiveTouches()
    {
        if (_pdfActiveTouchIds.Count == 0)
            return;
        List<int>? stale = null;
        foreach (var (id, device) in _pdfActiveTouchIds)
        {
            if (device.IsActive)
                continue;
            (stale ??= new List<int>()).Add(id);
        }
        if (stale == null)
            return;
        foreach (int id in stale)
        {
            _pdfActiveTouchIds.Remove(id);
            _pdfTouchPoints.Remove(id);
        }
    }

    /// <summary>当前活动手指的实时质心（PagesScrollViewer 视口坐标，缩放锚点用）；无跟踪点时返回 null。</summary>
    private System.Windows.Point? CurrentTouchCentroid()
    {
        if (_pdfTouchPoints.Count == 0)
            return null;
        double sx = 0, sy = 0;
        foreach (var p in _pdfTouchPoints.Values)
        {
            sx += p.X;
            sy += p.Y;
        }
        return new System.Windows.Point(sx / _pdfTouchPoints.Count, sy / _pdfTouchPoints.Count);
    }

    /// <summary>第二指落下：第一指已写满 100ms → 全局临时切多指书写（第一指不断笔，各指可写）；
    /// 否则停墨进入双指手势（缩放/平移，被中断笔画一律丢弃）。选区遮罩可见时不抑制——双指继续变换选区（ICA 语义）。</summary>
    private void PdfView_PreviewTouchDown(object? sender, TouchEventArgs e)
    {
        PurgeInactiveTouches();   // 抬指丢失的设备先剔除，防单指被当成双指（透传移动/误缩放）
        bool palm = IsPalmTouch(e);
        if (palm)
            return;   // 手掌擦除：手掌接触不计入第 2 指（否则会误触发停墨），也不进 _pdfActiveTouchIds
        if (_pdfActiveTouchIds.ContainsKey(e.TouchDevice.Id))
            return;   // 同一设备重复 Down（防重复计数导致首指时刻不更新）
        // 抑制态卡死自愈：上一手势的触点已全部失活（上面 PurgeInactiveTouches 已清空）却仍处于双指手势抑制中
        // → 这是全新单指输入，立即恢复 EditingMode 绑定/墨迹，避免新笔全走 None 管线（湿墨有、干墨没）
        if (_inkGestureSuppressed && _pdfActiveTouchIds.Count == 0)
            RestoreSuppressedInk();
        _pdfActiveTouchIds[e.TouchDevice.Id] = e.TouchDevice;
        if (_pdfActiveTouchIds.Count > 1)
        {
            EndSmartEraser();   // 第二指落下：停止智能擦继续擦（已擦批处理由下方保留/回滚结算）
            ResetEraserVisual();
        }
        if (_pdfActiveTouchIds.Count == 1)
        {
            _tempMultiFingerExitTimer?.Stop();   // 有手指重新落下：取消 1s 切回手势计时
            if (!_inkGestureSuppressed)
                CloseGestureCommitWindow();   // 新的主输入开始：上一手势的晚到提交窗口关闭（抑制中的恢复还要用基线，不在此清）
            _gestureEraseBaseSerial = _eraseBatchSerial;   // 记录手势开始前是否已有遗留擦除批次
            _pdfFirstTouchDownMs = Environment.TickCount64;   // 第一指落笔时刻（临时多指书写触发计时用）
            _touchGesture = TouchGestureKind.Undecided;
            _pdfTouchPoints.Clear();   // 清上一轮残留，只保留本次真实触点
            // 新手势第一指落下（前一接触已全部抬起）：清残留主设备/落笔登记，防抬笔丢失造成的僵尸主设备
            // 让后续设备永远采集不到湿墨；当前指若因此错过采集，在落点页按采集点/当前触点补建会话。
            foreach (var canvas in _pageInkCanvases)
            {
                if (canvas is not PageInkCanvas pc)
                    continue;
                pc.TraceStore.DropStale(_pdfActiveTouchIds.Keys);
                pc.Controller.PurgeDevicesExcept(_pdfActiveTouchIds.Keys);
                AdoptCurrentTouchSessionIfNeeded(pc, e.TouchDevice);
            }
        }
        else
        {
            _touchGesture = TouchGestureKind.Undecided;   // 新手势：重新判定 pan/zoom（同旧版）
        }
        _pdfTouchPoints[e.TouchDevice.Id] = e.TouchDevice.GetTouchPoint(PagesScrollViewer).Position;   // 位置跟踪：缩放锚点取实时质心
        _pdfTouchSetChanged = true;   // 换指帧：本帧不应用平移/缩放，防质心/平移量突变跳视图
        if (_viewModel.InkTool.IsMultiFingerInk)
            return;   // 多指书写开：不做第 2 指停墨，各指同时落笔成墨
        if (_pdfActiveTouchIds.Count < 2)
            return;   // 单指：正常书写
        if (_pdfTempMultiFinger)
            return;   // 临时多指书写中：各指正常自绘书写，不进入手势
        if (_inkGestureSuppressed)
            return;
        if (!_viewModel.InkTool.IsInkMode || IsAnySelectionCoverVisible)
            return;

        // 第一指已写满 100ms → 不进入手势，临时切多指书写（第一指不断笔继续写，全部抬手 1s 后切回手势模式）
        long firstAge = _pdfFirstTouchDownMs == 0 ? 0 : Environment.TickCount64 - _pdfFirstTouchDownMs;
        if (IsTempMultiFingerTrigger && firstAge >= TempMultiFingerHoldMs)
        {
            EnterTempMultiFingerMode();
            return;
        }

        // 橡皮：≥100ms 的擦除落账保留；<100ms 仍回滚（双指缩放不留痕）。须在基线记录之前：回滚会改变 Strokes.Count
        // 手势开始前就存在的批次（笔擦除未及时提交等）一律只提交、绝不回滚，防"擦掉的全回来"
        _pdfGestureKeepErase = false;
        if (_viewModel.InkTool.ActiveTool == InkToolMode.Eraser)
        {
            long age = _pdfFirstTouchDownMs == 0 ? -1 : Environment.TickCount64 - _pdfFirstTouchDownMs;
            _pdfGestureKeepErase = age >= StrokeKeepMinAgeMs;
            bool staleBatch = _eraseBatchSerial != 0 && _eraseBatchSerial == _gestureEraseBaseSerial;
            if (_pdfGestureKeepErase || staleBatch)
                FlushEraserBatch();              // 已擦部分/遗留批次提交为一条擦除历史（保留）
            else
            {
                try { RevertEraserBatchForGesture(); }
                catch { }
            }
        }

        foreach (var canvas in _pageInkCanvases)
        {
            if (canvas is PageInkCanvas pc)
                pc.Controller.AbortStroke();   // 停墨统一彻底清场（会话/主设备/落笔登记全清，防僵尸主设备）

            // EditingMode 是 OneWay 绑定，裸赋值会清绑定：摘绑定→置 None→（恢复时接回），同 MainWindow_ShapeDrawing 手法
            var modeProperty = InkCanvas.EditingModeProperty;
            var binding = BindingOperations.GetBindingExpression(canvas, modeProperty);
            int strokesBefore = canvas.Strokes.Count;
            if (!_suppressedStrokeBase.ContainsKey(canvas))
                _suppressedStrokeBase[canvas] = strokesBefore;   // 基线只记一次：恢复时删掉手势期间新增的全部笔画
            if (binding != null)
            {
                _suppressedEditingBindings[canvas] = binding.ParentBinding;
                BindingOperations.ClearBinding(canvas, modeProperty);
            }
            else
            {
                // 绑定已脱钩（如之前摘过没接回）：记原模式值，恢复时按值还原，不能整页跳过
                _suppressedEditingModes[canvas] = canvas.EditingMode;
            }
            canvas.EditingMode = InkCanvasEditingMode.None;
            // 切 None 时 WPF 可能把在绘笔画提交成干墨：一律移除（不保留、不重建；CodeInput 门不进撤销历史）
            RemoveNewStrokes(canvas, strokesBefore);
        }
        if (_viewModel.InkTool.ActiveTool != InkToolMode.Eraser)
            FlushEraserBatch();   // 手掌擦除批处理照旧落账；橡皮批处理手势期间只累积，结束时统一回滚
        _inkGestureSuppressed = true;
    }

    /// <summary>实时手指位置跟踪（缩放锚点=当前质心）：Preview 隧道 + handledEventsToo，InkCanvas 捕获触摸也能收到。
    /// 手掌手动擦除的逐段擦除也挂这里：画布自身的 TouchMove 在捕获转移后收不到。</summary>
    private void PdfView_PreviewTouchMove(object? sender, TouchEventArgs e)
    {
        if (_palmManualEraseDevices.TryGetValue(e.TouchDevice.Id, out var palmCanvas))
        {
            Point p = e.GetTouchPoint(palmCanvas).Position;
            Point last = _palmManualEraseLastPoint.TryGetValue(e.TouchDevice.Id, out var l) ? l : p;
            _palmManualEraseLastPoint[e.TouchDevice.Id] = p;
            double palmWidthScreen = _palmEraseDeviceWidths.TryGetValue(e.TouchDevice.Id, out var pw) ? pw : _palmEraseScreenSize;
            ErasePalmSegment(palmCanvas, last, p, palmWidthScreen / _viewModel.DisplayScale);
            ShowPalmEraserVisual(e.TouchDevice.Id, palmCanvas, p);
        }
        else if (_palmNativeEraseDevices.TryGetValue(e.TouchDevice.Id, out var nativePalmCanvas))
        {
            ShowPalmEraserVisual(e.TouchDevice.Id, nativePalmCanvas, e.GetTouchPoint(nativePalmCanvas).Position);
        }
        // 多指书写 + 橡皮：多设备手动擦除（多指同时擦）
        if (_multiEraserDevices.TryGetValue(e.TouchDevice.Id, out var multiDev))
            MoveMultiEraserDevice(e.TouchDevice.Id, e.GetTouchPoint(multiDev.Canvas).Position);
        if (!_pdfTouchPoints.ContainsKey(e.TouchDevice.Id))
            return;
        _pdfTouchPoints[e.TouchDevice.Id] = e.TouchDevice.GetTouchPoint(PagesScrollViewer).Position;
        if (_pdfTouchPoints.Count >= 2)
            PurgeInactiveTouches();   // 两指以上先剔失活设备：防陈旧点参与距离计算导致单指缩放
    }

    /// <summary>抬指：触摸数归零才恢复墨迹（中途抬一指不恢复，防残留手指误画）。</summary>
    private void PdfView_PreviewTouchUp(object? sender, TouchEventArgs e)
    {
        EndPalmEraseForDevice(e.TouchDevice.Id);   // 手掌擦除结束（主出口：祖先隧道事件，任何捕获归属都能收到）
        EndMultiEraserDevice(e.TouchDevice.Id);    // 多指书写 + 橡皮：该触摸设备抬起，结束其手动擦除会话
        EndSmartEraserTouchIfMatch(e.TouchDevice.Id);   // 智能擦触摸抬手兜底（祖先隧道优先级最高）
        _pdfTouchPoints.Remove(e.TouchDevice.Id);   // 无条件清理：不依赖计数集合是否同步（残留点会污染两指距离）
        bool wasTracked = _pdfActiveTouchIds.Remove(e.TouchDevice.Id);
        if (wasTracked)
            _pdfTouchSetChanged = true;             // 换指帧：本帧不应用平移/缩放，防质心/平移量突变跳视图
        PurgeInactiveTouches();   // 抬指丢失的设备一并剔除，防计数永不归零导致抑制状态无法恢复
        if (_pdfActiveTouchIds.Count == 0)
            _pdfTouchPoints.Clear();                // 全抬：清空残留点
        if (_pdfActiveTouchIds.Count != 0)
            return;
        _pdfFirstTouchDownMs = 0;   // 全部抬指：下一笔重新计时
        _touchGesture = TouchGestureKind.Undecided;
        if (_pdfTempMultiFinger)
        {
            // 临时多指书写：全部抬手后 1s 切回手势模式（期间再落指则 PreviewTouchDown 取消计时）
            EnsureTempExitTimer();
            _tempMultiFingerExitTimer!.Stop();
            _tempMultiFingerExitTimer.Start();
        }
        // 抬笔丢失兜底：所有手指已抬起，仍有未收笔会话则按最后一点补收笔（防僵尸湿墨/整笔丢失）。
        // 与手势抑制无关，始终执行；延迟到 Background，等原生笔画与抬笔处理先完成。
        foreach (var pageCanvas in _pageInkCanvases)
        {
            if (pageCanvas is not PageInkCanvas pc)
                continue;
            pc.TraceStore.TryTake(out _);   // 全抬：清残留采集点（抬笔丢失时 _deviceId 残留会阻止后续落笔记录）
            pc.Dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() =>
                {
                    // 期间已开始下一笔（触点重新按下）就不补收笔，避免误杀新会话
                    if (_pdfActiveTouchIds.Count == 0)
                        pc.Controller.FinalizeOrphanSessions();
                }));
        }

        if (!_inkGestureSuppressed)
            return;

        // 延迟到 Background 再恢复：被中断的那一笔可能在抬指后才由 InkCanvas 提交，
        // 立即恢复会漏删 → 抬手后残留一小截墨迹。此时已全部抬手，不会误删合法新笔。
        if (_pendingInkRestore)
            return;
        _pendingInkRestore = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RestoreSuppressedInk));
    }

    /// <summary>双指手势结束恢复墨迹：先删掉手势期间新增的笔画（含抬指后才提交的那一截），再接回 EditingMode 绑定。
    /// 删除走 CodeInput 门，不进撤销历史。</summary>
    private void RestoreSuppressedInk()
    {
        _pendingInkRestore = false;
        PurgeInactiveTouches();   // 残留失活设备先剔除：否则抑制永远无法解除（单指透传移动/书写混行的根因）
        if (_pdfActiveTouchIds.Count != 0)
        {
            // 期间又按下新手指：本次不恢复；下一次全部抬指时 PreviewTouchUp 会重新排队。
            // 不在这里反复排队，避免按住两根手指期间每帧都跑一次回调。
            return;
        }

        var prev = _currentCommitType;
        _currentCommitType = CommitReason.CodeInput;
        try
        {
            foreach (var (canvas, baseline) in _suppressedStrokeBase)
            {
                int removeFrom = Math.Clamp(baseline, 0, canvas.Strokes.Count);
                if (canvas.Strokes.Count <= removeFrom)
                    continue;
                var extra = new StrokeCollection();
                for (int i = removeFrom; i < canvas.Strokes.Count; i++)
                    extra.Add(canvas.Strokes[i]);
                ConsoleLog.Write("墨迹抑制", $"手势恢复清理晚到笔画: 笔画数={extra.Count}");
                canvas.Strokes.Remove(extra);
            }
        }
        finally
        {
            _currentCommitType = prev;
            // 基线暂不清：手势恢复后仍可能有 WPF 晚到的原生提交，
            // 由 PageInkCanvas_StrokeCollected 的"手势结束窗口"按丢弃规则处理，下一次主输入按下时统一清。
        }

        foreach (var (canvas, binding) in _suppressedEditingBindings)
            BindingOperations.SetBinding(canvas, InkCanvas.EditingModeProperty, binding);   // 接回绑定即自动求值回当前工具
        _suppressedEditingBindings.Clear();
        foreach (var (canvas, mode) in _suppressedEditingModes)
            canvas.EditingMode = mode;   // 无绑定的页面：按记录的原模式还原
        _suppressedEditingModes.Clear();
        _inkGestureSuppressed = false;   // 先解除抑制，UpdateEraserShapes 才能恢复真实橡皮形状
        if (_viewModel.InkTool.ActiveTool == InkToolMode.Eraser)
        {
            RevertEraserBatchForGesture();   // 保留擦除时累加器已被 Flush 清空 → 空操作
            UpdateEraserShapes();            // 恢复真实橡皮形状（按当前面积擦/墨迹擦模式）
        }
        _pdfGestureKeepErase = false;
        _gestureEndedCommitWindow = true;   // 打开晚到提交窗口：下一次主输入按下（或鼠标按下）时关闭
    }

    /// <summary>进入临时多指书写模式（第一指已写满 100ms 后第二指落下触发）：全局临时打开多指书写（不改用户设置开关），
    /// 各指由时间笔锋叠加层自绘并自提交；第一指不断笔——已有会话继续画，未武装无会话时用 TraceStore 采集点接管，
    /// 其余当前按下的手指补建会话（落点单点起步）。全部抬手后 1s 切回手势模式。</summary>
    private void EnterTempMultiFingerMode()
    {
        if (_pdfTempMultiFinger)
            return;
        _pdfTempMultiFinger = true;
        _tempMultiFingerExitTimer?.Stop();

        var activeIds = new List<int>(_pdfActiveTouchIds.Keys);
        foreach (var canvas in _pageInkCanvases)
        {
            if (canvas is not PageInkCanvas pc)
                continue;
            int strokesBefore = canvas.Strokes.Count;
            pc.Controller.SelfDrawAllDevices = true;   // false→true 不中断已有会话

            // 第一指（正在书写的页）：未武装无会话 → 用采集点接管，叠加层无缝续画同一笔
            int traceId = pc.TraceStore.ActiveDeviceId;
            if (traceId != -1 && !pc.Controller.HasSession(traceId))
            {
                int tabletId = pc.TraceStore.ActiveTabletDeviceId;
                if (pc.TraceStore.TryTake(out var keptPoints) && keptPoints.Count > 0)
                {
                    pc.Controller.BeginStroke(traceId, tabletId);
                    pc.Controller.AppendSamples(traceId, new StylusPointCollection(keptPoints));
                }
            }
            // 其余当前按下的手指（含触发切换的第二指）：落在本页且无会话 → 落点单点建会话
            foreach (var pair in _pdfActiveTouchIds)
            {
                int id = pair.Key;
                if (pc.Controller.HasSession(id))
                    continue;
                TouchDevice device = pair.Value;
                if (!IsPointInsideCanvas(canvas, device))
                    continue;
                Point p = device.GetTouchPoint(canvas).Position;
                int tabletId = 0;   // TouchDevice 无 TabletDevice 属性：自绘路径不依赖平板类型
                pc.Controller.BeginStroke(id, tabletId);
                pc.Controller.AppendSamples(id, new StylusPointCollection(new[] { new StylusPoint(p.X, p.Y, 0.5f) }));
            }

            bool selfDrawReady = false;
            foreach (int id in activeIds)
                if (pc.Controller.HasSession(id))
                {
                    selfDrawReady = true;
                    break;
                }
            // 摘绑 EditingMode 置 None（原生命中管线关闭，改由叠加层自绘）
            ApplySelfDrawEditingMode(pc, true);
            // 切 None 时 WPF 提交的原生干墨与自绘重复 → 删掉（无自绘会话时保留，避免丢墨）
            if (selfDrawReady)
                RemoveNewStrokes(canvas, strokesBefore);
        }
        _touchGesture = TouchGestureKind.Undecided;
        _pdfPanAllowed = false;
    }

    /// <summary>退出临时多指书写模式（全部抬手满 1s / 工具切换 / 切文档）：恢复用户多指书写设置与 EditingMode 绑定，
    /// 手势门随之恢复。</summary>
    private void ExitTempMultiFingerMode()
    {
        _tempMultiFingerExitTimer?.Stop();
        if (!_pdfTempMultiFinger)
            return;
        _pdfTempMultiFinger = false;
        _touchGesture = TouchGestureKind.Undecided;
        _pdfPanAllowed = false;
        RefreshTimePressureArmed();   // SelfDrawAllDevices→false（AbortStroke 清残留）+ 接回 EditingMode 绑定
    }

    /// <summary>1s 切回手势定时器（懒创建）：到期时仍无手指按下才退出；期间又落指则不退出，等下次全部抬手重新计时。</summary>
    private void EnsureTempExitTimer()
    {
        if (_tempMultiFingerExitTimer != null)
            return;
        _tempMultiFingerExitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(TempMultiFingerExitDelayMs) };
        _tempMultiFingerExitTimer.Tick += (_, _) =>
        {
            _tempMultiFingerExitTimer!.Stop();
            if (_pdfActiveTouchIds.Count == 0)
                ExitTempMultiFingerMode();
        };
    }

    /// <summary>当前触点落在该页且本应被时间笔锋采集（武装/自绘）但控制器无会话（如落笔时主设备被残留登记占用而错过采集）：
    /// 用 TraceStore 采集点或当前落点补建会话，让湿墨恢复。正常路径已有会话时直接跳过。</summary>
    private void AdoptCurrentTouchSessionIfNeeded(PageInkCanvas pc, TouchDevice device)
    {
        if (!(pc.Controller.CollectArmed || pc.Controller.ShieldArmed || pc.Controller.SelfDrawAllDevices))
            return;
        if (pc.Controller.HasSession(device.Id))
            return;
        if (!IsPointInsideCanvas(pc, device))
            return;
        int traceId = pc.TraceStore.ActiveDeviceId;
        if (traceId == device.Id && pc.TraceStore.HasPending)
        {
            int tabletId = pc.TraceStore.ActiveTabletDeviceId;
            if (pc.TraceStore.TryTake(out var points) && points.Count > 0)
            {
                pc.Controller.BeginStroke(traceId, tabletId);
                pc.Controller.AppendSamples(traceId, new StylusPointCollection(points));
                return;
            }
        }
        Point p = device.GetTouchPoint(pc).Position;
        pc.Controller.BeginStroke(device.Id, 0);   // TouchDevice 无 TabletDevice 属性：自绘路径不依赖平板类型
        pc.Controller.AppendSamples(device.Id, new StylusPointCollection(new[] { new StylusPoint(p.X, p.Y, 0.5f) }));
    }

    /// <summary>触点在页面画布范围内（页面坐标）。</summary>
    private static bool IsPointInsideCanvas(InkCanvas canvas, TouchDevice device)
    {
        Point p = device.GetTouchPoint(canvas).Position;
        return p.X >= 0 && p.Y >= 0 && p.X <= canvas.ActualWidth && p.Y <= canvas.ActualHeight;
    }

    /// <summary>用 CodeInput 门移除画布自 strokesBefore 起新增的笔画（不进撤销历史；笔画级簿记随事件正常回收）。</summary>
    private void RemoveNewStrokes(InkCanvas canvas, int strokesBefore)
    {
        if (canvas.Strokes.Count <= strokesBefore)
            return;
        var extra = new StrokeCollection();
        for (int i = strokesBefore; i < canvas.Strokes.Count; i++)
            extra.Add(canvas.Strokes[i]);
        var savedCommitType = _currentCommitType;
        _currentCommitType = CommitReason.CodeInput;
        try
        {
            canvas.Strokes.Remove(extra);
        }
        finally
        {
            _currentCommitType = savedCommitType;
        }
    }

    /// <summary>Ctrl + 滚轮缩放：以鼠标指针位置为锚点，同步布局后补偿偏移，避免异步补偿造成的闪烁。</summary>
    private void ScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Shift)
        {
            // Shift + 滚轮：横向滚动（滚轮向上 Delta>0 → 向左）；Shift+Ctrl 落入下方缩放分支
            e.Handled = true;
            PagesScrollViewer.ScrollToHorizontalOffset(PagesScrollViewer.HorizontalOffset - e.Delta);
            return;
        }

        if (Keyboard.Modifiers != ModifierKeys.Control)
            return;   // 普通滚轮交给 ListBox 内部 ScrollViewer 原生纵向滚动

        e.Handled = true;

        var sv = _pdfScrollViewer;
        // 按 delta 比例缩放（对齐 KillerPDF）：高精度滚轮/触控板的小 delta 产生连续平滑的倍率。
        double factor = Math.Pow(MainViewModel.ZoomStepFactor, e.Delta / 120.0);
        if (sv == null)
        {
            _viewModel.ZoomBy(factor);
            return;
        }

        double oldZoom = _viewModel.ZoomLevel;
        System.Windows.Point pos = e.GetPosition(PagesScrollViewer);   // 锚点坐标 = 外层视口
        double oldOffsetX = PagesScrollViewer.HorizontalOffset;
        double oldOffsetY = sv.VerticalOffset;

        // 已在 clamp 边界（ZoomLevel 未变化）：跳过布局与补偿，避免无效重排。
        if (!_viewModel.ZoomBy(factor))
            return;
        double ratio = _viewModel.ZoomLevel / oldZoom;

        // 强制同一帧内完成新布局，再基于缩放前的偏移补偿，
        // 使鼠标指向的内容点留在原地且不出现中间帧跳变。
        sv.UpdateLayout();
        PagesScrollViewer.ScrollToHorizontalOffset((oldOffsetX + pos.X) * ratio - pos.X);
        sv.ScrollToVerticalOffset((oldOffsetY + pos.Y) * ratio - pos.Y);
    }

    /// <summary>工具栏放大/缩小：以视口中心为锚点（复用 Ctrl+滚轮已验证的补偿公式），避免以内容左上角为中心放大时视图"漂走"。</summary>
    private void ZoomInButton_Click(object sender, RoutedEventArgs e) => ZoomAnchored(MainViewModel.ZoomStepFactor);

    private void ZoomOutButton_Click(object sender, RoutedEventArgs e) => ZoomAnchored(1.0 / MainViewModel.ZoomStepFactor);

    private void ZoomAnchored(double factor)
    {
        if (_pdfScrollViewer is not { } sv)
        {
            _viewModel.ZoomBy(factor);
            return;
        }
        double oldZoom = _viewModel.ZoomLevel;
        // 视口中心：水平取外层视口，垂直取纵向滚动容器（ListBox 内部）
        var center = new System.Windows.Point(PagesScrollViewer.ViewportWidth / 2, sv.ViewportHeight / 2);
        double oldOffsetX = PagesScrollViewer.HorizontalOffset;
        double oldOffsetY = sv.VerticalOffset;

        if (!_viewModel.ZoomBy(factor))
            return;   // 已在 clamp 边界（ZoomLevel 未变化）：跳过布局与补偿
        double ratio = _viewModel.ZoomLevel / oldZoom;

        sv.UpdateLayout();   // 同帧完成新布局再补偿，与滚轮路径同款防闪烁
        PagesScrollViewer.ScrollToHorizontalOffset((oldOffsetX + center.X) * ratio - center.X);
        sv.ScrollToVerticalOffset((oldOffsetY + center.Y) * ratio - center.Y);
    }

    /// <summary>工具栏逆时针旋转：页面视图旋转 -90°。</summary>
    private void RotateCounterClockwiseButton_Click(object sender, RoutedEventArgs e) => RotatePdfView(-90);

    /// <summary>工具栏顺时针旋转：页面视图旋转 +90°。</summary>
    private void RotateClockwiseButton_Click(object sender, RoutedEventArgs e) => RotatePdfView(90);

    /// <summary>旋转当前页（顺时针为正），保持当前页在视口中的相对位置，并立即持久化逐页旋转态。</summary>
    private void RotatePdfView(int delta)
    {
        if (!_viewModel.HasPdf)
            return;

        int page = _viewModel.CurrentPage;
        double rel = 0;
        if (_pdfScrollViewer is { } sv)
        {
            double pageTop = _viewModel.GetPageVerticalOffset(page - 1);
            double pageHeight = _viewModel.GetPageVerticalOffset(page) - pageTop;   // 当前页高（含页间距近似）
            if (pageHeight > 0)
                rel = Math.Clamp((sv.VerticalOffset - pageTop) / pageHeight, 0.0, 1.0);
        }

        _viewModel.RotateCurrentPage(delta);

        if (_pdfScrollViewer is { } after)
        {
            after.UpdateLayout();   // 槽位宽高已交换：先完成布局再按页内比例恢复滚动位置
            double newTop = _viewModel.GetPageVerticalOffset(page - 1);
            double newHeight = _viewModel.GetPageVerticalOffset(page) - newTop;
            after.ScrollToVerticalOffset(newTop + rel * newHeight);
            PagesScrollViewer.ScrollToHorizontalOffset(Math.Max(0, PagesScrollViewer.ScrollableWidth / 2));   // 旋转后宽页居中
            _viewModel.UpdateVisiblePages(after.VerticalOffset, after.ViewportHeight);   // 该页位图已置空：立即按新方向重渲染
        }

        // 缩略图尺寸/方向变化后需重新加载（VM 已清该页位图并复位加载范围）
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_thumbScrollViewer != null)
            {
                _viewModel.UpdateVisibleThumbnails(_thumbScrollViewer.VerticalOffset,
                    _thumbScrollViewer.ViewportHeight, _thumbScrollViewer.ExtentHeight);
            }
        }));

        SaveViewStateNow();   // 旋转态立即写入侧车 db（关闭时 FlushInkStore 会再全量写一次）
    }

    /// <summary>视口宽度变化时按新宽度重新渲染页面；同时同步一次可见页（打开后视口首次就绪也走这里）。</summary>
    private void ScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 取内容视口宽（已排除纵向滚动条），列宽公式才能真正让内容宽等于视口宽，避免恒有横向滚动的几像素
        double w = PagesScrollViewer.ViewportWidth;
        if (w <= 1)
            w = e.NewSize.Width;   // 模板尚未就绪时回退元素宽
        // Collapsed 状态下尺寸为 0：不能写回 ViewModel，否则宽度适配系数会被算成下限，打开瞬间页面缩成一条
        if (w > 1)
            _viewModel.ViewportWidth = (int)Math.Floor(w);
        if (_pdfScrollViewer != null)
            _viewModel.UpdateVisiblePages(_pdfScrollViewer.VerticalOffset, _pdfScrollViewer.ViewportHeight);
    }

    /// <summary>页面容器加载后绑定滚动容器，并注入高 DPI 缩放系数（ScrollChanged 已在 XAML 挂接，不重复订阅）。</summary>
    private void PagesControl_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateDpiScale();
        _pdfScrollViewer = PagesScrollViewer;
        // 打开瞬间就按正确的内容视口宽计算列宽（SizeChanged 未必先于此处触发）
        if (_pdfScrollViewer.ViewportWidth > 1)
            _viewModel.ViewportWidth = (int)Math.Floor(_pdfScrollViewer.ViewportWidth);
        _viewModel.UpdateVisiblePages(_pdfScrollViewer.VerticalOffset, _pdfScrollViewer.ViewportHeight);
    }

    /// <summary>窗口移到不同 DPI 显示器时更新渲染缩放系数，并触发去抖重渲染保持清晰。</summary>
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateDpiScale();
    }

    /// <summary>把窗口 DPI 缩放注入 ViewModel（用于计算渲染分辨率）。</summary>
    private void UpdateDpiScale()
    {
        _viewModel.DpiScale = Math.Max(1.0, VisualTreeHelper.GetDpi(this).DpiScaleX);
    }

    /// <summary>滚动时加载可见页。</summary>
    private void ScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_pdfScrollViewer == null)
            return;

        // 视口宽变化（纵向滚动条出现/消失、缩略图侧栏开合）时按真实内容视口重算列宽：
        // ScrollViewer.ViewportWidth 在布局结束后的 ScrollChanged 里才是新值，
        // SizeChanged 阶段读到的是上一轮布局的旧值（会把列宽算宽 → 残留横向滚动范围）。
        if (Math.Abs(e.ViewportWidthChange) > 0.5 && _pdfScrollViewer.ViewportWidth > 1)
            _viewModel.ViewportWidth = (int)Math.Floor(_pdfScrollViewer.ViewportWidth);

        _viewModel.UpdateVisiblePages(_pdfScrollViewer.VerticalOffset, _pdfScrollViewer.ViewportHeight);
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T t)
                yield return t;
            foreach (var sub in FindVisualChildren<T>(child))
                yield return sub;
        }
    }

    // ══════════ 墨迹批注：页面 InkCanvas 跟踪 / 面积擦批处理 / 撤销注册 / 墨迹选项菜单 ══════════

    /// <summary>清空当前显示页的墨迹（橡皮菜单滑动清空调用）：绕开面积擦累加器后整体移除，并登记一条可撤销的擦除历史。
    /// 返回是否成功清空（页码非法或本就无墨迹=false，调用方据此决定是否切换模式/关菜单）。</summary>
    public bool ClearCurrentPageInk()
    {
        if (_viewModel.CurrentPage < 1 || _viewModel.CurrentPage > _viewModel.Pages.Count)
            return false;
        var page = _viewModel.Pages[_viewModel.CurrentPage - 1];
        var removed = new StrokeCollection(page.Strokes);
        if (removed.Count == 0)
            return false;
        // 橡皮激活时 StrokesChanged 会入面积擦累加器（只在页面 MouseUp/TouchUp 提交，Popup 内不会触发）→
        // 用 CodeInput 门早退绕开（笔画订阅簿记在其之前仍会完成），清完手动提交同款擦除历史（可撤销）
        var prev = _currentCommitType;
        _currentCommitType = CommitReason.CodeInput;
        try
        {
            page.Strokes.Clear();
        }
        finally
        {
            _currentCommitType = prev;
        }
        _viewModel.InkTool.TimeMachine.CommitStrokeEraseHistory(removed, targetStrokes: page.Strokes);
        // 清空墨迹同步清掉该页可见激光层（激光无干墨，不在 Strokes 里）
        foreach (var c in _pageInkCanvases)
        {
            if (c is PageInkCanvas pc && ReferenceEquals(pc.DataContext, page))
                pc.Controller.ClearLaserStrokes();
        }
        return true;
    }


    /// <summary>页面 InkCanvas 加载：跟踪该页 StrokeCollection 的变更（供撤销注册），并登记到画布列表。</summary>
    private void InkCanvas_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not InkCanvas inkCanvas || inkCanvas.DataContext is not PageModel page)
            return;
        TrackStrokeCollection(page);
        if (!_pageInkCanvases.Contains(inkCanvas))
            _pageInkCanvases.Add(inkCanvas);
        // 手掌擦除：Loaded 可能多次触发，先摘后挂防重复订阅（橡皮菜单「手掌擦除」开关的落笔入口）
        inkCanvas.TouchDown -= PageCanvas_PalmTouchDown;
        inkCanvas.TouchDown += PageCanvas_PalmTouchDown;
        // 手写笔入口：InkCanvas 会处理笔事件，必须 handledEventsToo；Up 补提交擦除批次（TouchUp 不覆盖笔），
        // Down 关闭上一手势的晚到提交窗口（新手输入开始，窗口内不再有合法笔画）
        if (_pageStylusUpHandler != null)
        {
            inkCanvas.RemoveHandler(UIElement.StylusUpEvent, _pageStylusUpHandler);
            inkCanvas.AddHandler(UIElement.StylusUpEvent, _pageStylusUpHandler, true);
        }
        if (_pageStylusDownHandler != null)
        {
            inkCanvas.RemoveHandler(UIElement.StylusDownEvent, _pageStylusDownHandler);
            inkCanvas.AddHandler(UIElement.StylusDownEvent, _pageStylusDownHandler, true);
        }
        AttachSmartEraserHandlers(inkCanvas);
        CreateEraserVisualForCanvas(inkCanvas);
        AttachEraserVisualHandlers(inkCanvas);
        // 触摸捕获丢失兜底：Up 可能收不到，残留 id 会让后续 100ms 判定恒 false
        inkCanvas.LostTouchCapture -= PageCanvas_LostTouchCapture;
        inkCanvas.LostTouchCapture += PageCanvas_LostTouchCapture;
        // 与旧版一致：非选择工具时页面画布参与 Manipulation（双指在画布上也能建立 ManipulationDevice，3% 锁存生效）；
        // 仅选择工具关闭（ICA BtnSelect_Click 语义：单指触摸要留给套索）
        inkCanvas.IsManipulationEnabled = _viewModel.InkTool.ActiveTool != InkToolMode.Select;
        // 无条件设置黑板擦 EraserShape：避免首次悬停落到 InkCanvas 默认的方形 StylusShape（尺寸/比例都与设置不符）。
        // 只应用本画布：每页加载都遍历全部画布会在上万页时退化为 O(N²)
        ApplyEraserShapeTo(inkCanvas, _viewModel.InkTool.IsStrokeEraser);
        ApplyInkCursorTo(inkCanvas);   // 新页面画布加载后立即应用当前自定义光标

        // 时间笔锋：把生长叠加层挂到页面 Grid（InkCanvas 之后 → 覆盖在干墨之上），并同步武装状态与缩放
        if (inkCanvas is PageInkCanvas pageCanvas)
        {
            if (pageCanvas.Controller.Overlay.Parent is null && inkCanvas.Parent is Panel host)
                host.Children.Add(pageCanvas.Controller.Overlay);
            pageCanvas.Controller.AttachOverlay();   // 幂等：挂渲染宿主（独立渲染线程 / 失败回退 UI 线程）
            // 自绘笔画提交（多指副设备 / 硬笔屏蔽模式）：Loaded 可能多次触发，先退后挂防重复订阅
            if (_selfDrawHandlers.Remove(pageCanvas, out var oldHandler))
                pageCanvas.Controller.StrokeReady -= oldHandler;
            Action<Stroke, int> selfDrawHandler = (stroke, deviceId) => CommitSelfDrawnStroke(pageCanvas, stroke, deviceId);
            _selfDrawHandlers[pageCanvas] = selfDrawHandler;
            pageCanvas.Controller.StrokeReady += selfDrawHandler;
            // 激光笔淡出消失入撤销栈（同一批一起消失的多笔合并一条；页面画布可能被虚拟化重建，先退后挂防重复订阅）
            if (_laserHandlers.Remove(pageCanvas, out var oldLaserHandler))
                pageCanvas.Controller.LaserStrokesVanished -= oldLaserHandler;
            Action<List<LaserStrokeSnapshot>> laserHandler = snapshots =>
                _viewModel.InkTool.TimeMachine.CommitLaserStrokesVanishedHistory(snapshots, pageCanvas.Strokes);
            _laserHandlers[pageCanvas] = laserHandler;
            pageCanvas.Controller.LaserStrokesVanished += laserHandler;
            // 只同步本画布（同样避免每页加载遍历全部画布）
            ComputeInkArming(out bool armed, out bool shield, out bool ignorePressure);
            ApplyInkArmingTo(pageCanvas, armed, shield, ignorePressure);
        }

        // 形状手绘兜底：新页加载时若正处于形状模式，显式置 None（绑定已传播，防首帧竞态）。
        // EditingMode 是 OneWay 绑定，直接本地赋值会清掉绑定，之后该页不再随工具切换同步；
        // 故先摘绑定、赋值、再把原绑定接回（同 CommitPendingPdfStroke 手法）。
        if (_viewModel.InkTool.ShapeDrawMode != 0)
        {
            var modeProperty = InkCanvas.EditingModeProperty;
            var binding = BindingOperations.GetBindingExpression(inkCanvas, modeProperty);
            if (binding != null)
                BindingOperations.ClearBinding(inkCanvas, modeProperty);
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            if (binding != null)
                BindingOperations.SetBinding(inkCanvas, modeProperty, binding.ParentBinding);
        }

        // 停顿强制识别：每页画布挂一个追踪器（配置经活值 lambda 读设置，修改即时生效；Unloaded 时释放）。
        // 流程为"先试后断"：停顿时用临时笔画试识别，命中才断笔提交替换，未命中不断笔。
        if (!_pauseTrackers.ContainsKey(inkCanvas))
        {
            var pageCanvasForPause = inkCanvas;
            _pauseTrackers[inkCanvas] = new PauseInkToShapeTracker(
                inkCanvas,
                isEnabled: () => _viewModel.Settings.IsPauseInkToShapeEnabled,
                getDelayMs: () => _viewModel.Settings.PauseInkToShapeDelayMs,
                getTolerancePx: () => _viewModel.Settings.PauseInkToShapeTolerancePx,
                canTrigger: () => CanPauseTriggerPdf(pageCanvasForPause),
                tryPauseRecognizeAsync: (deviceId, pending) =>
                    TryPauseRecognizeProvisionalPdfAsync(pageCanvasForPause, deviceId, pending));
        }

        // 在绘点采集挂在 PageInkCanvas 的笔线程插件上（TraceStore），此处无需再创建 UI 层采集器

        // UInk Media 导入的页面图片（位于墨迹下方）：Loaded 可能多次触发，先清旧图再按模型重建
        AttachPageImages(inkCanvas, page);
    }

    private const string PageImageTag = "uink-page-image";

    /// <summary>按 PageModel.Images 重建页面图片子元素（InkCanvas.Children；不可命中，不参与墨迹选择/擦除）。</summary>
    private void AttachPageImages(InkCanvas inkCanvas, PageModel page)
    {
        for (int i = inkCanvas.Children.Count - 1; i >= 0; i--)
        {
            if (inkCanvas.Children[i] is Image { Tag: PageImageTag })
                inkCanvas.Children.RemoveAt(i);
        }
        foreach (var rec in page.Images)
        {
            if (rec.Png == null || rec.Png.Length == 0 || !(rec.Width > 0) || !(rec.Height > 0)) continue;
            var bmp = DecodePageImage(rec.Png);
            if (bmp == null) continue;
            var img = new Image
            {
                Source = bmp,
                Width = rec.Width,
                Height = rec.Height,
                Stretch = Stretch.Fill,
                Opacity = Math.Clamp(rec.Opacity, 0, 1),
                Tag = PageImageTag,
                IsHitTestVisible = false
            };
            InkCanvas.SetLeft(img, rec.X);
            InkCanvas.SetTop(img, rec.Y);
            if (rec.Matrix is { Length: 6 })
            {
                var m = new Matrix(rec.Matrix[0], rec.Matrix[1], rec.Matrix[2], rec.Matrix[3], rec.Matrix[4], rec.Matrix[5]);
                if (!m.IsIdentity) img.RenderTransform = new MatrixTransform(m);
            }
            inkCanvas.Children.Add(img);
        }
    }

    private static BitmapSource? DecodePageImage(byte[] png)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(png);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex)
        {
            App.Log("PDF页图片解码", ex);
            return null;
        }
    }

    /// <summary>停顿强制识别触发门（PDF 宿主）：画笔工具、非荧光笔、非形状模式、内建墨迹模式。
    /// 多指书写（含运行时临时多指书写）时停用（对齐画板多触摸模式：断笔切 EditingMode 会丢多指湿墨）。</summary>
    private bool CanPauseTriggerPdf(InkCanvas canvas)
        => _viewModel.InkTool.ActiveTool == InkToolMode.Pen
           && !_viewModel.InkTool.DrawingAttributes.IsHighlighter
           && _viewModel.InkTool.ShapeDrawMode == 0
           && !(_viewModel.InkTool.IsMultiFingerInk || _pdfTempMultiFinger)
           && canvas.EditingMode == InkCanvasEditingMode.Ink;

    /// <summary>停顿强制识别·试识别（PDF 宿主）：用在绘点集构建的临时笔画（不入画布）先判定，
    /// 命中才断笔提交 <see cref="CommitPendingPdfStroke"/> 并替换图形；未命中什么都不发生，笔迹不断。
    /// 命中回调里复查触发门与落笔会话（停顿后已抬笔/切工具则放弃，抬笔走正常收笔识别兜底）。</summary>
    private async Task<bool> TryPauseRecognizeProvisionalPdfAsync(
        InkCanvas canvas, int deviceId, IReadOnlyList<System.Windows.Input.StylusPoint> pending)
    {
        if (pending.Count < 2)
            return false;
        var provisional = new Stroke(new StylusPointCollection(pending))
        {
            DrawingAttributes = canvas.DefaultDrawingAttributes.Clone()
        };
        return await _inkToShape.TryPauseCorrectProvisionalAsync(provisional, canvas.Strokes,
            () => CanPauseTriggerPdf(canvas)
                  && _pauseTrackers.TryGetValue(canvas, out var tracker) && tracker.IsTracking(deviceId)
                ? CommitPendingPdfStroke(canvas, pending)
                : null);
    }

    /// <summary>提交页面画布上正在绘制的笔画（停顿强制识别用）。瞬时切换 EditingMode 让 InkCanvas 结束本次
    /// 在绘输入（WPF 语义是<b>丢弃</b>湿墨而非提交，实测已确认），故切换后按笔画数判断：确实提交了就取新笔画，
    /// 否则用追踪器采集的点重建一条补回画布，保证墨迹不会凭空消失。时间笔锋叠加层随后中断清理。
    /// EditingMode 在 XAML 上是 OneWay 绑定，直接本地赋值会把绑定清掉（之后切工具不再同步），
    /// 故先摘绑定、切换模式、再把原绑定接回。</summary>
    private Stroke? CommitPendingPdfStroke(InkCanvas canvas, IReadOnlyList<StylusPoint> pending)
    {
        var modeProperty = InkCanvas.EditingModeProperty;
        var binding = BindingOperations.GetBindingExpression(canvas, modeProperty);
        if (binding != null)
            BindingOperations.ClearBinding(canvas, modeProperty);

        int before = canvas.Strokes.Count;
        var originalMode = canvas.EditingMode;
        canvas.EditingMode = InkCanvasEditingMode.None;
        canvas.EditingMode = originalMode;   // 结束在绘输入并恢复原模式，减少副作用

        if (binding != null)
            BindingOperations.SetBinding(canvas, modeProperty, binding.ParentBinding);

        bool committedByCanvas = canvas.Strokes.Count > before;
        var stroke = committedByCanvas ? canvas.Strokes[^1] : RebuildPendingStroke(canvas, pending);
        if (canvas is PageInkCanvas pageCanvas)
            pageCanvas.Controller.AbortStroke();   // 清时间笔锋湿墨叠加层，防残留

        return stroke;
    }

    /// <summary>用追踪器采集的点重建在绘笔画并补入画布：模式切换会丢弃湿墨，必须自己补回，否则墨迹直接消失。
    /// 补入后走既有收笔处理（伪压力 / 时间笔锋定格 + 正常识别排队），与正常收笔完全一致。</summary>
    private Stroke? RebuildPendingStroke(InkCanvas canvas, IReadOnlyList<StylusPoint> pending)
        => pending.Count < 2 ? null : RebuildStrokeFromPoints(canvas, pending);

    /// <summary>用给定点集重建一条笔画：克隆当前画笔属性 → 入集合（StrokesChanged → 正常入撤销历史）
    /// → 补发 StrokeCollected 走既有收笔处理（伪压力/笔锋/墨迹纠正/时间笔锋定格）。
    /// 单点也保留（原地点击即圆点，与原生 InkCanvas 一致）；空格集返回 null。</summary>
    private Stroke? RebuildStrokeFromPoints(InkCanvas canvas, IReadOnlyList<StylusPoint> pending)
    {
        if (pending.Count < 1)
            return null;
        var stroke = new Stroke(new StylusPointCollection(pending))
        {
            DrawingAttributes = canvas.DefaultDrawingAttributes.Clone()
        };
        canvas.Strokes.Add(stroke);   // 墨迹固化（StrokesChanged → 记入撤销历史）
        PageInkCanvas_StrokeCollected(canvas, new InkCanvasStrokeCollectedEventArgs(stroke));
        return stroke;
    }

    /// <summary>页面 InkCanvas 卸载：移除时间笔锋叠加层并中断正在进行的生长（新文档重建容器时防视觉树与帧订阅泄漏）。</summary>
    private void InkCanvas_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not PageInkCanvas pageCanvas)
            return;
        // 卸载页若为当前选择页：清引用并隐藏窗口级选择工具栏（防悬空引用与幽灵工具栏）
        if (_selectionInkCanvas == pageCanvas)
        {
            _selectionInkCanvas = null;
            BorderStrokeSelectionControl.Visibility = Visibility.Collapsed;
            StrokeManipulationHistory = null;
            ResetSelectionTransformGestureState();
        }
        pageCanvas.Controller.AbortStroke();
        // 生命周期清理：画布可能因滚出可见范围被销毁（重容器虚拟化），必须注销登记与笔画集合订阅，
        // 否则 _pageInkCanvases 残留已销毁画布、StrokesChanged 重复订阅
        if (pageCanvas.DataContext is PageModel page)
            UntrackStrokeCollection(page.Strokes);
        UntrackStrokeCollection(pageCanvas.Strokes);   // DataContext 已清空时按画布自身集合兜底
        _pageInkCanvases.Remove(pageCanvas);
        // 自绘笔画提交处理程序退订（控制器随画布重建时防旧页处理器残留）
        if (_selfDrawHandlers.Remove(pageCanvas, out var selfDrawHandler))
            pageCanvas.Controller.StrokeReady -= selfDrawHandler;
        if (_laserHandlers.Remove(pageCanvas, out var laserHandler))
            pageCanvas.Controller.LaserStrokesVanished -= laserHandler;
        _selfDrawBindings.Remove(pageCanvas);   // 多指书写摘下的原绑定随画布释放，防字典持有已卸载页
        _selfDrawActive.Remove(pageCanvas);
        EndMultiEraserForCanvas(pageCanvas);   // 卸载页上的多指橡皮设备结束，防视觉/会话残留
        pageCanvas.Controller.DetachOverlay();   // 先释放渲染线程 VisualTarget/视觉层，再移除 Overlay
        if (pageCanvas.Controller.Overlay.Parent is Panel host)
            host.Children.Remove(pageCanvas.Controller.Overlay);
        // 手掌擦除：画布卸载即解除订阅；结束该画布上的全部手掌擦除设备（含 EditingMode 绑定还原）
        pageCanvas.TouchDown -= PageCanvas_PalmTouchDown;
        EndAllPalmEraseForCanvas(pageCanvas);
        // 停顿强制识别追踪器随页面释放（新文档重建容器时防定时器与事件订阅泄漏）
        if (_pauseTrackers.Remove(pageCanvas, out var tracker))
            tracker.Dispose();
        // 手写笔入口随页面摘除
        if (_pageStylusUpHandler != null)
            pageCanvas.RemoveHandler(UIElement.StylusUpEvent, _pageStylusUpHandler);
        if (_pageStylusDownHandler != null)
            pageCanvas.RemoveHandler(UIElement.StylusDownEvent, _pageStylusDownHandler);
        DetachSmartEraserHandlers(pageCanvas);
        if (ReferenceEquals(_smartEraserCanvas, pageCanvas))
            EndSmartEraser();
        DetachEraserVisualHandlers(pageCanvas);
        if (ReferenceEquals(_eraserVisualCanvas, pageCanvas))
            ResetEraserVisual();
        RemoveEraserVisualForCanvas(pageCanvas);
        pageCanvas.LostTouchCapture -= PageCanvas_LostTouchCapture;
    }

    /// <summary>触点捕获丢失（Up 可能收不到）：清空触摸计数与位置，防残留 id 让 100ms 判定永久失效。</summary>
    private void PageCanvas_LostTouchCapture(object? sender, TouchEventArgs e)
    {
        if (e.TouchDevice == null)
            return;
        // 仅剔除真正抬起的设备：Manipulation/缩放接管捕获也会触发本事件，手指仍按着时删除 id 会让计数提前归零 →
        // RestoreSuppressedInk 提前执行、首指时间被清零（长笔画被误判 <100ms），湿墨被中止后抬手冒出 WPF 原生笔画
        if (!e.TouchDevice.IsActive && _pdfActiveTouchIds.Remove(e.TouchDevice.Id))
            _pdfTouchPoints.Remove(e.TouchDevice.Id);
        // 形状手绘同样依赖本画布的抬指：捕获丢失时清掉输入门控，防 shapeTouchIds 残留导致后续画不上。
        // 仅清已失活设备：Manipulation 接管捕获也会触发本事件，手指仍按着时不能把活动 id 删掉
        if (!e.TouchDevice.IsActive)
        {
            shapeTouchIds.Remove(e.TouchDevice.Id);
            if (shapeTouchIds.Count == 0)
                shapeIsWaitUntilNextTouchDown = false;
        }
        EndPalmEraseForDevice(e.TouchDevice.Id);   // 捕获丢失时同样结束手掌擦除，防残留状态
        if (!e.TouchDevice.IsActive)
            EndMultiEraserDevice(e.TouchDevice.Id);   // 捕获丢失时不残留多指橡皮设备
        if (_pdfActiveTouchIds.Count == 0 && !e.TouchDevice.IsActive)
        {
            _pdfTouchPoints.Clear();
            _pdfFirstTouchDownMs = 0;
        }
    }

    /// <summary>把「时间笔锋是否可用」（时间笔锋 + 画笔模式 + 非荧光笔）与缩放/压感开关同步给所有页面控制器。
    /// 失去武装时控制器会立即中断当前笔画并清空叠加层，避免模式切换残留湿墨。</summary>
    private void RefreshTimePressureArmed()
    {
        ComputeInkArming(out bool armed, out bool shield, out bool ignorePressure);
        foreach (var canvas in _pageInkCanvases)
            ApplyInkArmingTo(canvas, armed, shield, ignorePressure);
    }

    /// <summary>计算当前墨迹武装状态（时间笔锋 / 硬笔屏蔽 / 等宽），并同步共享 DA 的 IgnorePressure。
    /// 与画布无关，供全局刷新与新画布挂载共用。</summary>
    private void ComputeInkArming(out bool armed, out bool shield, out bool ignorePressure)
    {
        // 形状手绘模式下必须解除武装：形状模式 ActiveTool 仍是 Pen，插件会在笔线程继续采集并绘制湿墨叠加层，
        // 表现为"绘制几何时墨迹线与图形同时出现"，抬笔/下次输入才随 AbortStroke 清空（"墨迹线消失"）。
        bool isLaser = _viewModel.InkTool.InkType == InkPenType.Laser;
        armed = !isLaser
                && _viewModel.InkTool.InkStyle == 3
                && _viewModel.InkTool.ActiveTool == InkToolMode.Pen
                && !_viewModel.InkTool.DrawingAttributes.IsHighlighter
                && _viewModel.InkTool.ShapeDrawMode == 0;
        // 屏蔽模式（0/1 笔锋 + 硬笔）：屏蔽默认湿墨、叠加层等宽自绘（与时间笔锋互斥，依 InkStyle 分流）
        shield = !isLaser
                 && _viewModel.InkTool.InkStyle is 0 or 1
                 && !_viewModel.InkTool.PressureEnabled
                 && _viewModel.InkTool.ActiveTool == InkToolMode.Pen
                 && !_viewModel.InkTool.DrawingAttributes.IsHighlighter
                 && _viewModel.InkTool.ShapeDrawMode == 0;
        // 等宽：默认（开关关）荧光笔忽略硬件压力，开关开时荧光笔与软笔同权吃压；关闭笔锋(2)+硬笔同样走 WPF 渲染层开关（不再抬笔归一）
        ignorePressure = (_viewModel.InkTool.DrawingAttributes.IsHighlighter
                          && !_viewModel.Settings.HighlighterPressureEnabled)
                         || (_viewModel.InkTool.InkStyle == 2 && !_viewModel.InkTool.PressureEnabled)
                         || isLaser;
        _viewModel.InkTool.DrawingAttributes.IgnorePressure = ignorePressure;   // 放循环前：ApplyCurrentColor 以 Clone 重建，克隆链继承
    }

    /// <summary>把武装状态应用到单个页面画布（新挂载画布只应用自己，不遍历全部画布）。</summary>
    private void ApplyInkArmingTo(InkCanvas canvas, bool armed, bool shield, bool ignorePressure)
    {
        if (canvas is not PageInkCanvas pageCanvas)
            return;
        pageCanvas.Controller.DisplayScale = _viewModel.DisplayScale;
        pageCanvas.Controller.PressureEnabled = _viewModel.InkTool.PressureEnabled;
        pageCanvas.Controller.GrowMs = _viewModel.Settings.TimePenGrowMs;
        pageCanvas.Controller.HighlighterPressureEnabled = _viewModel.Settings.HighlighterPressureEnabled;
        pageCanvas.Controller.ShortInkLengthPx = _viewModel.Settings.ShortInkLengthPx;
        pageCanvas.Controller.SetCollectArmed(armed);
        pageCanvas.Controller.SetShieldArmed(shield);
        bool laser = _viewModel.InkTool.InkType == InkPenType.Laser
                     && _viewModel.InkTool.ActiveTool == InkToolMode.Pen
                     && _viewModel.InkTool.ShapeDrawMode == 0;
        pageCanvas.Controller.SetLaserArmed(laser);
        // 多指书写全自绘：画笔模式下关闭原生命中管线，全部设备由叠加层自绘并自提交。
        // 必须带工具门：橡皮/选择/形状下不能自绘，否则会边擦边写。
        // 多指书写 + 橡皮：同样摘绑置 None，由多指手动橡皮引擎接管（多指同时擦）。
        bool multiFinger = IsMultiFingerSelfDraw;
        bool manualEraser = IsMultiFingerManualEraser;
        pageCanvas.Controller.SelfDrawAllDevices = multiFinger;
        ApplySelfDrawEditingMode(pageCanvas, multiFinger || manualEraser);
        pageCanvas.DefaultDrawingAttributes.IgnorePressure = ignorePressure;   // 各页共享 VM DA 实例，幂等直改（对齐 ApplyEraserShapeForMode 写法）
        // 同步湿墨渲染配置/DA 快照：直接传 VM 的最新 DA（换色时页面绑定可能晚于本通知更新，读画布会拿到旧颜色）
        pageCanvas.Controller.SyncWetAttributes(_viewModel.InkTool.DrawingAttributes);
    }

    /// <summary>多指书写全自绘生效条件（与 ApplyInkArmingTo 共用，必须同源）：画笔工具 + 非形状手绘；
    /// 含运行时临时多指书写模式（不改用户设置开关）。</summary>
    private bool IsMultiFingerSelfDraw
        => (_viewModel.InkTool.IsMultiFingerInk || _pdfTempMultiFinger)
           && _viewModel.InkTool.ActiveTool == InkToolMode.Pen
           && _viewModel.InkTool.ShapeDrawMode == 0;

    /// <summary>多指书写全自绘时把该页 EditingMode 摘绑并置 None（关闭原生命中管线），关闭时接回原绑定。
    /// 原绑定是 XAML 的 OneWay 绑定，直接赋值会丢绑定，必须"摘→赋值→接回"。
    /// 多指书写 + 橡皮（手动多指橡皮）共用同一摘绑机制。</summary>
    private void ApplySelfDrawEditingMode(PageInkCanvas canvas, bool selfDraw)
    {
        var modeProperty = InkCanvas.EditingModeProperty;
        if (selfDraw)
        {
            if (_selfDrawActive.Contains(canvas))
            {
                // 已进入自绘态：只确保值仍为 None（防止其它同步路径改回）
                if (canvas.EditingMode != InkCanvasEditingMode.None)
                    canvas.EditingMode = InkCanvasEditingMode.None;
                return;
            }
            var expression = BindingOperations.GetBindingExpression(canvas, modeProperty);
            if (expression?.ParentBinding is BindingBase binding)
            {
                _selfDrawBindings[canvas] = binding;
                BindingOperations.ClearBinding(canvas, modeProperty);
            }
            canvas.EditingMode = InkCanvasEditingMode.None;
            _selfDrawActive.Add(canvas);
        }
        else if (_selfDrawActive.Remove(canvas))
        {
            if (_selfDrawBindings.Remove(canvas, out var saved))
                BindingOperations.SetBinding(canvas, modeProperty, saved);
            EndAllPalmEraseForCanvas(canvas);   // 自绘模式结束：手动手掌擦除语义不再成立，清掉残态
        }
    }

    /// <summary>按擦除模式同步全部页面画布 EraserShape（照画板 EraserIcon_Click / EraserIconByStrokes_Click）：
    /// 墨迹擦=EllipseStylusShape(5,5)（形状不参与整笔擦命中，仅避免面积擦点擦光标残留）；
    /// 面积擦=按 EraserSize 的 38:56 黑板擦矩形，宽 = EraserSize ÷ DisplayScale（页面坐标，整层
    /// ScaleTransform 放大后屏幕恒为 EraserSize DIP，与画板粗细一致）。须在 EditingMode 变更之前调用（先形状后模式）。</summary>
    public void ApplyEraserShapeForMode(bool strokeEraser)
    {
        foreach (var canvas in _pageInkCanvases)
            ApplyEraserShapeTo(canvas, strokeEraser);
    }

    /// <summary>把擦除形状应用到单个页面画布（新挂载画布只应用自己，避免每页加载都遍历全部画布）。</summary>
    private void ApplyEraserShapeTo(InkCanvas canvas, bool strokeEraser)
    {
        if (strokeEraser)
        {
            canvas.EraserShape = new EllipseStylusShape(5, 5);
            return;
        }
        double size = _viewModel.InkTool.EraserSize / _viewModel.DisplayScale;
        canvas.EraserShape = new RectangleStylusShape(size, InkCircleCursor.EraserBoardHeight(size));
    }

    private void UpdateEraserShapes()
        => ApplyEraserShapeForMode(_viewModel.InkTool.IsStrokeEraser);

    /// <summary>更新页面画布光标（消除"小一圈"）：WPF 内置光标不乘祖先的整层 ScaleTransform
    /// （dotnet/wpf EditBehavior.GetElementTransformMatrix 只读 InkCanvas 自身变换），DisplayScale≠1 时
    /// 内置橡皮/笔尖光标必然比实际擦除区域/笔迹小一圈。故橡皮与"关画笔光标的批注"改用自定义光标
    /// （橡皮 = 黑板擦位图，笔尖 = 圆点），尺寸 = 实际尺寸的屏幕大小（任何缩放下与实际严格等大）；
    /// "开画笔光标的批注"与浏览模式保持 WPF 内置。
    /// 手掌擦除期间光标直径 = 手掌接触面积算出的擦除洞（与洞严格等大），不再用橡皮粗细。
    /// EraserShape / DrawingAttributes / ForceCursor 等粗细逻辑零改动。</summary>
    /// <summary>面积擦/智能擦工具（非墨迹擦）画布使用空白光标；多指书写 + 橡皮的手动多指橡皮（含墨迹擦）也用空白光标。</summary>
    private bool IsPointEraserCursorMode
        => _viewModel.InkTool.ActiveTool == InkToolMode.Eraser
           && _viewModel.InkTool.ShapeDrawMode == 0
           && (_viewModel.InkTool.EraserMode != 2 || IsMultiFingerManualEraser);

    /// <summary>画布是否使用空白光标：工具橡皮的面积擦/智能擦，或正在手掌擦除的画布；其余画布正常光标。
    /// 橡皮外观由画布内 EraserBoardVisual 绘制（含手掌擦除）。</summary>
    private bool IsBlankCursorCanvas(InkCanvas canvas)
        => IsPointEraserCursorMode || _palmEraseCanvases.Contains(canvas);

    private void UpdateInkCursor()
    {
        bool ensureTried = false;
        bool? custom = null;
        foreach (var canvas in _pageInkCanvases)
        {
            if (IsBlankCursorCanvas(canvas))
            {
                AssignBlankCursor(canvas);
                continue;
            }
            if (!ensureTried)
            {
                custom = EnsureInkCursor();
                ensureTried = true;
            }
            if (custom == null)
                continue;   // 光标位图创建失败：保持现状
            AssignInkCursor(canvas, custom.Value);
        }
    }

    /// <summary>把光标应用到单个页面画布（新挂载画布只应用自己，不遍历全部画布）。</summary>
    private void ApplyInkCursorTo(InkCanvas canvas)
    {
        if (IsBlankCursorCanvas(canvas))
        {
            AssignBlankCursor(canvas);
            return;
        }
        bool? custom = EnsureInkCursor();
        if (custom == null)
            return;
        AssignInkCursor(canvas, custom.Value);
    }

    private static void AssignBlankCursor(InkCanvas canvas)
    {
        canvas.UseCustomCursor = true;
        canvas.Cursor = Cursors.None;
    }

    /// <summary>按当前工具准备光标位图。返回 true=使用自定义光标，false=交还 WPF 内置，null=创建失败（调用方不改画布）。
    /// 黑板擦改走空白光标 + 画布视觉对象，这里只保留笔尖自定义光标。</summary>
    private bool? EnsureInkCursor()
    {
        var tool = _viewModel.InkTool.ActiveTool;
        if (tool != InkToolMode.Pen || _viewModel.InkTool.InkType == InkPenType.Laser || _viewModel.InkTool.ShowPenCursor)
        {
            // 开画笔光标的批注（Cursor="Pen" + ForceCursor，保持现状）、墨迹擦/浏览/选择等：交还 WPF 内置光标
            return false;
        }

        // 笔尖屏幕尺寸 = DA 宽高 × 整层 DisplayScale；光标与笔尖同形（荧光笔竖长方形 / 毛笔斜椭圆 / 普通圆点）
        var da = _viewModel.InkTool.DrawingAttributes;
        double w = da.Width * _viewModel.DisplayScale;
        double h = da.Height * _viewModel.DisplayScale;
        bool isRect = da.StylusTip == StylusTip.Rectangle;
        double rotateDeg = da.StylusTipTransform.IsIdentity ? 0 : InkToolViewModel.BrushTipAngleDeg;
        if (!isRect && rotateDeg != 0)
            w *= InkToolViewModel.BrushTipSquash;   // 斜椭圆：圆点先横向压扁再旋转（与笔尖变换同序）

        // 光标尺寸严格跟随笔迹（不设最小下限）；上限 256 DIP 由 InkCircleCursor.Create 等比处理
        var color = da.Color;
        // 宽或高变化 ≥1 DIP 或 形状/旋转/颜色变化 就重建（亚像素差异不可见）
        if (_inkCursor == null || Math.Abs(_inkCursorWidth - w) >= 1.0 || Math.Abs(_inkCursorHeight - h) >= 1.0 ||
            _inkCursorIsRect != isRect || _inkCursorRotateDeg != rotateDeg || _inkCursorColor != color)
        {
            double dpi = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            var created = InkCircleCursor.CreatePenTip(w, h, dpi, color, isRect, rotateDeg);
            if (created == null)
                return null;
            var old = _inkCursor;
            _inkCursor = created;            // 先赋新再释放旧：避免销毁仍被画布引用的光标句柄
            _inkCursorWidth = w;
            _inkCursorHeight = h;
            _inkCursorIsRect = isRect;
            _inkCursorRotateDeg = rotateDeg;
            _inkCursorColor = color;
            old?.Dispose();
        }
        return true;
    }

    /// <summary>把已准备好的光标赋给一张画布（custom=false 时还原 XAML 默认）。</summary>
    private void AssignInkCursor(InkCanvas canvas, bool custom)
    {
        if (custom)
        {
            canvas.UseCustomCursor = true;   // UseCustomCursor=true 时 InkCanvas 不再拦截 QueryCursor，Cursor 直接生效
            canvas.Cursor = _inkCursor!.Cursor;
            return;
        }
        canvas.UseCustomCursor = false;
        canvas.Cursor = Cursors.Pen;   // 还原 XAML 默认：橡皮/笔尖分支曾覆盖为自定义光标，残留会让 ForceCursor 显示旧光标（橡皮→墨迹卡橡皮样式）
    }

    private void TrackStrokeCollection(PageModel page)
    {
        if (_trackedStrokePages.ContainsKey(page.Strokes))
            return;

        _trackedStrokePages[page.Strokes] = page.PageIndex;
        page.Strokes.StrokesChanged += PageStrokes_StrokesChanged;
    }

    private void UntrackStrokeCollection(StrokeCollection strokes)
    {
        if (!_trackedStrokePages.Remove(strokes))
            return;

        strokes.StrokesChanged -= PageStrokes_StrokesChanged;
    }

    /// <summary>打开/关闭文档（Pages 整体替换）时解除旧页订阅并清空橡皮批处理/手势/形状输入状态。</summary>
    private void Pages_CollectionChanged()
    {
        foreach (var strokes in _trackedStrokePages.Keys.ToList())
            UntrackStrokeCollection(strokes);
        _strokePage.Clear();   // 与 _trackedStrokePages 同步清（换文档防串页）
        EndSmartEraser();
        EndAllMultiEraser();
        ResetEraserVisual();
        AddedStroke = null;
        ReplacedStroke = null;
        _eraseTargetStrokes = null;
        _pageInkCanvases.Clear();
        // 手势与形状输入状态全量复位：旧画布已销毁，任何残留（失活触摸 id、抑制标志、基线）都会毒化新文档
        _pdfActiveTouchIds.Clear();
        _pdfTouchPoints.Clear();
        _pdfFirstTouchDownMs = 0;
        _touchGesture = TouchGestureKind.Undecided;
        _pdfTouchSetChanged = false;
        _pendingInkRestore = false;
        _inkGestureSuppressed = false;
        _pdfGestureKeepErase = false;
        _pdfTempMultiFinger = false;
        _tempMultiFingerExitTimer?.Stop();
        _suppressedStrokeBase.Clear();
        _suppressedEditingBindings.Clear();
        _suppressedEditingModes.Clear();
        _gestureEndedCommitWindow = false;
        _eraseBatchSerial = 0;
        _gestureEraseBaseSerial = 0;
        ResetShapeInputState();
        PagesScrollViewer.IsManipulationEnabled = true;   // 新文档页面按当前工具重新挂载时再按形状模式设置
    }

    // ────────── 批注笔锋（ICA MW_SimulatePressureAndInkToShape.cs 的伪压力移植）──────────
    // 仅处理"无硬件压力"的输入（鼠标/手指所有点压力恒 0.5）；真压感笔保留原样，荧光笔不参与。
    // InkStyle：0=点集笔锋（收笔出锋），1=速率笔锋（快细慢粗），2=关闭笔锋，3=时间笔锋（落笔 250ms 内实时变粗）。

    /// <summary>时间笔锋自绘笔画提交（多指书写 / 硬笔屏蔽模式）：先入集合（触发撤销与脏页标记），
    /// 再走与原生收笔同一套处理（冻结/笔锋/墨迹纠正）。控制器在此之后自行清场。</summary>
    private void CommitSelfDrawnStroke(PageInkCanvas canvas, Stroke stroke, int deviceId)
    {
        canvas.Strokes.Add(stroke);
        PageInkCanvas_StrokeCollected(canvas, new InkCanvasStrokeCollectedEventArgs(stroke));
    }

    /// <summary>批注笔画收集：按笔锋设置改写 StylusPoints 的假压力（与画板 inkCanvas_StrokeCollected 同款）。
    /// 时间笔锋（case 3）在下方提前处理：其封顶正是逐点硬件压力，必须先于真压感判定与笔锋改写返回。</summary>
    private void PageInkCanvas_StrokeCollected(object sender, InkCanvasStrokeCollectedEventArgs e)
    {
        try
        {
            // 双指手势抑制期间（以及手势刚恢复后的晚到提交窗口）：原生管线偶尔仍会把被中断的笔画提交出来
            // → 整笔移除（CodeInput 门，不写撤销历史）。自绘笔画不在此列。
            // 窗口内不会有合法新笔：任何新手输入都会先 CloseGestureCommitWindow。
            bool lateWindow = !_inkGestureSuppressed && _gestureEndedCommitWindow;
            if ((_inkGestureSuppressed || lateWindow)
                && !e.Stroke.ContainsPropertyData(TimePressureController.SelfDrawnDeviceGuid)
                && sender is InkCanvas gestureCanvas && gestureCanvas.Strokes.Contains(e.Stroke))
            {
                ConsoleLog.Write("墨迹抑制", $"删除抑制/晚到窗口提交笔画: 点数={e.Stroke.StylusPoints.Count}, 抑制中={_inkGestureSuppressed}, 晚到窗口={lateWindow}");
                var savedCommitType = _currentCommitType;
                _currentCommitType = CommitReason.CodeInput;
                try { gestureCanvas.Strokes.Remove(e.Stroke); }
                finally { _currentCommitType = savedCommitType; }
                return;
            }

            // 荧光笔不参与笔锋（画板以 inkColor>100 判别，批注侧等价判据是 IsHighlighter）
            if (e.Stroke.DrawingAttributes.IsHighlighter)
                return;

            // 墨迹纠正（ICA InkToShape 同位置：荧光笔排除之后、压感/笔锋改写之前）：命中则整笔换成规范图形
            if (sender is PageInkCanvas shapeCanvas && shapeCanvas.DataContext is PageModel shapePage)
                _inkToShape.OnStrokeCollected(e.Stroke, shapePage.Strokes);

            // 时间笔锋：湿墨阶段已由叠加层按时间生长实时呈现，此处只需把各点最终压力定格写回
            if (_viewModel.InkTool.InkStyle == 3)
            {
                if (sender is PageInkCanvas timeCanvas)
                {
                    // 自绘笔画（多指副设备）按它自己的设备会话定格；原生笔画走主设备会话
                    if (e.Stroke.ContainsPropertyData(TimePressureController.SelfDrawnDeviceGuid))
                        timeCanvas.Controller.FreezeFinalize(
                            (int)e.Stroke.GetPropertyData(TimePressureController.SelfDrawnDeviceGuid),
                            e.Stroke, _viewModel.InkTool.PressureEnabled);
                    else
                        timeCanvas.Controller.FreezeFinalize(e.Stroke, _viewModel.InkTool.PressureEnabled);
                }
                return;
            }

            // 原生收墨笔画（主设备）的会话由控制器在抬笔后按 Background 优先级清场；
            // 多指书写时不能整页中止（会误杀其他手指的湿墨）。

            // 真压感判定（与压感归一合并为单次路径）：压感开启且存在真实压感输入（任一点压力≠0.5 且 ≠0）
            // → 保留硬件压力，不做假笔锋。压感关闭时跳过判定：下方笔锋公式输出只由位置/速度决定
            // （不读输入压力），原"先整笔 flatten 归一 0.5 → 再检测 → 再重建"的前置 flatten 对输出
            // 无贡献，省去一笔全量 StylusPointCollection 重建拷贝（case 0 的 n==1 例外在分支内处理）。
            if (_viewModel.InkTool.PressureEnabled)
            {
                foreach (var stylusPoint in e.Stroke.StylusPoints)
                {
                    if ((stylusPoint.PressureFactor > 0.501 || stylusPoint.PressureFactor < 0.5) && stylusPoint.PressureFactor != 0)
                        return;
                }
            }

            switch (_viewModel.InkTool.InkStyle)
            {
                case 1: // 速率笔锋
                    {
                        StylusPointCollection stylusPoints = new StylusPointCollection();
                        int n = e.Stroke.StylusPoints.Count - 1;

                        for (int i = 0; i <= n; i++)
                        {
                            double speed = GetAnnotationPointSpeed(
                                e.Stroke.StylusPoints[Math.Max(i - 1, 0)].ToPoint(),
                                e.Stroke.StylusPoints[i].ToPoint(),
                                e.Stroke.StylusPoints[Math.Min(i + 1, n)].ToPoint());
                            StylusPoint point = new StylusPoint();
                            if (speed >= 0.25)
                                point.PressureFactor = (float)(0.5 - 0.3 * (Math.Min(speed, 1.5) - 0.3) / 1.2);
                            else if (speed >= 0.05)
                                point.PressureFactor = (float)0.5;
                            else
                                point.PressureFactor = (float)(0.5 + 0.4 * (0.05 - speed) / 0.05);
                            point.X = e.Stroke.StylusPoints[i].X;
                            point.Y = e.Stroke.StylusPoints[i].Y;
                            stylusPoints.Add(point);
                        }
                        e.Stroke.StylusPoints = stylusPoints;
                    }
                    break;
                case 0: // 点集笔锋
                    {
                        StylusPointCollection stylusPoints = new StylusPointCollection();
                        int n = e.Stroke.StylusPoints.Count - 1;
                        double pressure = 0.1;
                        int x = 10;
                        if (n <= 1)
                        {
                            // 1~2 点笔画（含原地点击的单点圆点）不改写；压感关闭时仍需归一 0.5
                            // n == 0 必须在此早退：下方 0.4 * (n - i) / n 会除零得到 NaN
                            if (!_viewModel.InkTool.PressureEnabled)
                            {
                                var flattened2 = new StylusPointCollection();
                                foreach (var stylusPoint2 in e.Stroke.StylusPoints)
                                    flattened2.Add(new StylusPoint(stylusPoint2.X, stylusPoint2.Y, 0.5f));
                                e.Stroke.StylusPoints = flattened2;
                            }
                            return;
                        }
                        if (n >= x)
                        {
                            for (int i = 0; i < n - x; i++)
                            {
                                StylusPoint point = new StylusPoint
                                {
                                    PressureFactor = (float)0.5,
                                    X = e.Stroke.StylusPoints[i].X,
                                    Y = e.Stroke.StylusPoints[i].Y
                                };
                                stylusPoints.Add(point);
                            }
                            for (int i = n - x; i <= n; i++)
                            {
                                StylusPoint point = new StylusPoint
                                {
                                    PressureFactor = (float)((0.5 - pressure) * (n - i) / x + pressure),
                                    X = e.Stroke.StylusPoints[i].X,
                                    Y = e.Stroke.StylusPoints[i].Y
                                };
                                stylusPoints.Add(point);
                            }
                        }
                        else
                        {
                            for (int i = 0; i <= n; i++)
                            {
                                StylusPoint point = new StylusPoint
                                {
                                    PressureFactor = (float)(0.4 * (n - i) / n + pressure),
                                    X = e.Stroke.StylusPoints[i].X,
                                    Y = e.Stroke.StylusPoints[i].Y
                                };
                                stylusPoints.Add(point);
                            }
                        }
                        e.Stroke.StylusPoints = stylusPoints;
                    }
                    break;
                case 2: // 关闭笔锋：不改写；等宽由硬笔 IgnorePressure 在渲染层实现（RefreshTimePressureArmed 同步），不再抬笔归一
                    break;
            }
        }
        catch
        {
            // 笔锋属视觉增强，任何异常直接放弃改写，保留原笔画
        }
    }

    /// <summary>IUWM InfoBar 浮动通知（中下侧、默认成功样式）：新通知插到旧通知上方，滑入显示，3 秒后滑出消失。</summary>
    private const double FloatingTipSlideOffset = 30;

    public void ShowFloatingTip(string message,
        iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity severity = iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Success)
    {
        var bar = new iNKORE.UI.WPF.Modern.Controls.InfoBar
        {
            Severity = severity,
            Message = message,
            IsOpen = true,
            Margin = new Thickness(0, 0, 0, 8),   // 通知间距
            HorizontalAlignment = HorizontalAlignment.Center,   // 各条按自身内容独立宽度，且逐条居中
            MaxWidth = 700,                                     // 通知最宽 700px，超出换行
            RenderTransform = new TranslateTransform(),
        };
        FloatingTipPanel.Children.Insert(0, bar);   // 新通知在旧通知上方

        // 滑入：从下方浮起（Y +30→0）+ 淡入
        var transform = (TranslateTransform)bar.RenderTransform;
        var showDuration = new Duration(TimeSpan.FromMilliseconds(200));
        var showEase = new CircleEase();
        transform.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(FloatingTipSlideOffset, 0, showDuration) { EasingFunction = showEase });
        bar.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, showDuration) { EasingFunction = showEase });

        // 3 秒后滑出消失（每条通知独立计时）
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            AnimateFloatingTipClose(bar);
        };
        timer.Start();
    }

    /// <summary>单条通知消失动画：淡出 + 高度收合（底部间距同步收合）——上方通知随之平滑下落补位，200ms CircleEase；
    /// 结束后收起并移出容器。</summary>
    private void AnimateFloatingTipClose(iNKORE.UI.WPF.Modern.Controls.InfoBar bar)
    {
        var duration = new Duration(TimeSpan.FromMilliseconds(200));
        var ease = new CircleEase();
        var opacityAnim = new DoubleAnimation(1, 0, duration) { EasingFunction = ease };
        bar.BeginAnimation(OpacityProperty, opacityAnim);

        if (bar.ActualHeight < 1)
        {
            // 尚未完成布局（异常路径）：直接移除
            bar.IsOpen = false;
            FloatingTipPanel.Children.Remove(bar);
            return;
        }

        // 高度从当前值收合到 0、底部间距同步到 0：重排由布局驱动，上方通知下落过程平滑
        bar.BeginAnimation(HeightProperty,
            new DoubleAnimation(bar.ActualHeight, 0, duration) { EasingFunction = ease });
        bar.BeginAnimation(MarginProperty,
            new ThicknessAnimation(new Thickness(0, 0, 0, 8), new Thickness(0), duration) { EasingFunction = ease });

        var finished = false;
        void Finish()
        {
            if (finished) return;
            finished = true;
            bar.IsOpen = false;
            FloatingTipPanel.Children.Remove(bar);
        }
        opacityAnim.Completed += (_, _) => Finish();
    }

    /// <summary>相邻三点平均移动速度（ICA GetPointSpeed 原样）。</summary>
    private static double GetAnnotationPointSpeed(System.Windows.Point point1, System.Windows.Point point2, System.Windows.Point point3)
    {
        return (Math.Sqrt((point1.X - point2.X) * (point1.X - point2.X) + (point1.Y - point2.Y) * (point1.Y - point2.Y))
            + Math.Sqrt((point3.X - point2.X) * (point3.X - point2.X) + (point3.Y - point2.Y) * (point3.Y - point2.Y)))
            / 20;
    }

    /// <summary>面积擦按下：仅按橡皮大小设置 EraserShape（直径直接=EraserSize，对齐 ICA）。
    /// 手掌擦除中形状已由 PageCanvas_PalmTouchDown 按触点接触面积设好，不被橡皮粗细覆盖。
    /// 批处理累加器不在此预建——画板样式为 StrokesChanged 首事件自建（预建会在拖拽于画布外结束时滞留脏批次）。</summary>
    private void InkCanvas_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not InkCanvas inkCanvas)
            return;

        // 新的鼠标输入开始：上一手势的晚到提交窗口关闭（手势抑制中不清，恢复还要用基线）
        if (!_inkGestureSuppressed)
            CloseGestureCommitWindow();

        // 手掌擦除中：形状已由 PageCanvas_PalmTouchDown 按触点接触面积设好，不要被橡皮粗细覆盖
        if (_palmEraseCanvases.Contains(inkCanvas))
            return;

        // 多指书写 + 橡皮：鼠标作为手动多设备擦除引擎的一个设备（多指同时擦时鼠标也可用）
        if (IsMultiFingerManualEraser && !_inkGestureSuppressed
            && e.ChangedButton == MouseButton.Left && e.StylusDevice == null)
        {
            HideEraserVisual();   // 隐藏悬停单视觉并清指针来源：按下期间由多设备引擎的独立视觉显示
            _eraserVisualPointerKind = EraserPointerKind.None;
            _eraserVisualTouchId = null;
            StartMultiEraserDevice(MouseMultiEraserDeviceId, inkCanvas, e.GetPosition(inkCanvas), isPalm: false);
            if (_multiEraserDevices.ContainsKey(MouseMultiEraserDeviceId))
                inkCanvas.CaptureMouse();
            return;
        }

        // 智能擦：手动会话接管（鼠标来源且未处于手势抑制；手写笔/触摸走各自入口）
        if (IsSmartEraserActive && !_inkGestureSuppressed && _smartEraserSession == null
            && e.ChangedButton == MouseButton.Left && e.StylusDevice == null)
        {
            StartSmartEraser(inkCanvas, e.GetPosition(inkCanvas), EraserPointerKind.Mouse);
            if (_smartEraserSession != null)
                inkCanvas.CaptureMouse();
            return;
        }

        if (_viewModel.InkTool.ActiveTool == InkToolMode.Eraser && !_viewModel.InkTool.IsStrokeEraser && !IsSmartEraserActive)
        {
            // 与 UpdateEraserShapes 同款补偿：页面坐标 ÷ DisplayScale，屏幕擦除洞恒为 EraserSize
            double size = _viewModel.InkTool.EraserSize / _viewModel.DisplayScale;
            inkCanvas.EraserShape = new RectangleStylusShape(size, InkCircleCursor.EraserBoardHeight(size));
        }
        // 墨迹擦：不重设形状（保持 5×5，画板同款——按下重设会把面积擦大矩形写回，点擦光标白方块复现）

        // 起笔后在画布上保持鼠标捕获：笔画经过墨迹栏/弹出面板区域时输入仍路由到本画布，不断开墨迹收集
        // （落点在墨迹栏上时事件到不了画布，天然保持"禁止在墨迹栏起笔"）。
        if (e.ChangedButton == MouseButton.Left && e.StylusDevice == null && ShouldCaptureCanvasInputForInk)
        {
            inkCanvas.CaptureMouse();
            try { inkCanvas.CaptureStylus(); } catch { }
        }
    }

    /// <summary>画布起笔后是否需要捕获输入（笔/普通橡皮、非形状手绘、非手势抑制、无选区遮罩）：
    /// 起笔后经过墨迹栏/弹出面板仍保持路由到画布，只禁止在墨迹栏区域起笔。</summary>
    private bool ShouldCaptureCanvasInputForInk
        => !_inkGestureSuppressed && !IsAnySelectionCoverVisible
           && _viewModel.InkTool.ShapeDrawMode == 0
           && (_viewModel.InkTool.ActiveTool == InkToolMode.Pen
               || (_viewModel.InkTool.ActiveTool == InkToolMode.Eraser && !IsSmartEraserActive));

    /// <summary>是否手掌接触：橡皮菜单「手掌擦除」开关开、处于批注书写/橡皮工具、非形状/选择遮罩、
    /// 接触宽度超阈值（笔尖档 10 / 手指档 30，由「笔尖模式」开关选择）。选择/形状模式不介入。</summary>
    private bool IsPalmTouch(TouchEventArgs e)
        => _viewModel.Settings.IsPalmEraseEnabled
           && (_viewModel.InkTool.ActiveTool == InkToolMode.Pen || _viewModel.InkTool.ActiveTool == InkToolMode.Eraser)
           && _viewModel.InkTool.ShapeDrawMode == 0
           && !IsAnySelectionCoverVisible
           // 反向笔尖无需特判：其接触面积远小于 50/175 阈值，天然不会命中（TouchEventArgs 无 StylusDevice 可查）
           && PalmEraseMetrics.IsTouchEraseAllowed()
           && PalmEraseMetrics.GetTouchBoundWidth(e)
              > (_viewModel.Settings.IsNibModeEnabled
                 ? _viewModel.Settings.NibModeBoundsWidth
                 : _viewModel.Settings.FingerModeBoundsWidth);

    /// <summary>手掌擦除（仅书写模式，画板 Main_Grid_TouchDown 等价）：摘 EditingMode 绑定 → EraseByPoint，
    /// 尺寸 = 触点接触面积 √(W×H) ÷DisplayScale 抵消整层缩放（判定仍按触点宽度阈值），
    /// 并把光标切为橡皮（UpdateInkCursor 按 _palmEraseCanvases 状态）。
    /// 多指书写全自绘时 EditingMode 恒为 None，切模式会打断其他手指的会话 → 改走手动擦除（不动 EditingMode）。
    /// 结束统一走 EndPalmEraseForDevice：触摸捕获转移后画布收不到 Up，必须由 ScrollViewer 隧道兜底。</summary>
    private void PageCanvas_PalmTouchDown(object? sender, TouchEventArgs e)
    {
        if (sender is not InkCanvas canvas || !_viewModel.InkTool.IsInkMode)
            return;
        // 触摸起笔后在画布上保持 Touch 捕获：手指经过墨迹栏/弹出面板区域时仍路由到画布，不断开墨迹收集
        if (ShouldCaptureCanvasInputForInk)
        {
            try { canvas.CaptureTouch(e.TouchDevice); } catch { }
        }
        EndPalmEraseForDevice(e.TouchDevice.Id);   // 同设备号再次落下 = 上次抬指丢失，先清残留（防"边写边擦"）
        bool laserMode = _viewModel.InkTool.InkType == InkPenType.Laser
                         && _viewModel.InkTool.ActiveTool == InkToolMode.Pen
                         && _viewModel.InkTool.ShapeDrawMode == 0;
        if (laserMode)
        {
            // 激光模式：手掌不落墨、不擦除，只丢弃该设备可能已建立的激光会话
            if (canvas is PageInkCanvas laserPalmCanvas)
                laserPalmCanvas.Controller.AbortStroke(e.TouchDevice.Id);
            return;
        }
        bool selfDraw = IsMultiFingerSelfDraw;
        bool eraserTool = _viewModel.InkTool.ActiveTool == InkToolMode.Eraser;
        if (canvas.EditingMode != InkCanvasEditingMode.Ink && !selfDraw && !eraserTool)
            return;                                   // 选择/形状模式不介入（橡皮模式也触发手掌擦）
        if (_inkGestureSuppressed || !IsPalmTouch(e))
            return;                                   // 双指手势进行中让位

        // 手掌不是书写设备：丢弃它可能已建立的时间笔锋会话，防止手掌湿墨被画出来
        if (canvas is PageInkCanvas palmCanvas)
            palmCanvas.Controller.AbortStroke(e.TouchDevice.Id);

        // 手掌擦除尺寸 = 触点接触面积 ÷3（对齐 ICA：仅 TouchDown 设一次，不随 TouchMove 逐帧更新）
        _palmEraseScreenSize = PalmEraseMetrics.GetTouchFootprintSize(e);          // 光标尺寸与洞同源
        _palmEraseDeviceWidths[e.TouchDevice.Id] = _palmEraseScreenSize;           // 按设备独立记录（多手掌各自尺寸）
        double size = _palmEraseScreenSize / _viewModel.DisplayScale;               // 页面坐标抵消缩放

        if (selfDraw || eraserTool)
        {
            // 自绘模式 / 橡皮模式：不切到 EraseByPoint（会打断其他手指湿墨或多指橡皮管线），改为手动路径擦除
            canvas.EraserShape = new RectangleStylusShape(size, InkCircleCursor.EraserBoardHeight(size));
            // 非多指橡皮的原生橡皮模式（面积擦 EraseByPoint / 墨迹擦 EraseByStroke）：手掌落指时原生橡皮同样会
            // 命中该触摸设备（墨迹擦会整笔误删、面积擦只用小洞），故临时摘绑置 None 屏蔽原生处理，结束恢复；
            // 多指书写 + 橡皮与智能擦的 EditingMode 本已是 None，无需处理。
            if (eraserTool && !selfDraw && !IsMultiFingerManualEraser
                && canvas.EditingMode != InkCanvasEditingMode.None)
            {
                var eraserModeProperty = InkCanvas.EditingModeProperty;
                var eraserBinding = BindingOperations.GetBindingExpression(canvas, eraserModeProperty);
                if (eraserBinding != null)
                    BindingOperations.ClearBinding(canvas, eraserModeProperty);
                canvas.EditingMode = InkCanvasEditingMode.None;
                _palmNativeEraseDevices[e.TouchDevice.Id] = canvas;   // 结束手掌擦时按既有原生分支恢复 EditingMode
            }
            _palmManualEraseDevices[e.TouchDevice.Id] = canvas;
            Point p = e.GetTouchPoint(canvas).Position;
            _palmManualEraseLastPoint[e.TouchDevice.Id] = p;
            ErasePalmSegment(canvas, p, p, size);   // 落点立即擦一下（按下即擦，不等移动）
            _palmEraseCanvases.Add(canvas);
            UpdateInkCursor();   // 手掌擦除期间画布用空白光标（尺寸=手掌洞由视觉对象绘制），抬手/卸载恢复
            ShowPalmEraserVisual(e.TouchDevice.Id, canvas, p);
            return;
        }

        canvas.EraserShape = new RectangleStylusShape(size, InkCircleCursor.EraserBoardHeight(size));

        var modeProperty = InkCanvas.EditingModeProperty;                        // 照 CommitPendingPdfStroke 手法
        var binding = BindingOperations.GetBindingExpression(canvas, modeProperty);
        if (binding != null)
            BindingOperations.ClearBinding(canvas, modeProperty);
        canvas.EditingMode = InkCanvasEditingMode.EraseByPoint;

        _palmNativeEraseDevices[e.TouchDevice.Id] = canvas;
        _palmEraseCanvases.Add(canvas);
        UpdateInkCursor();   // 手掌擦除期间画布用空白光标（尺寸=手掌洞由视觉对象绘制），抬手/卸载恢复
        ShowPalmEraserVisual(e.TouchDevice.Id, canvas, e.GetTouchPoint(canvas).Position);
    }

    /// <summary>结束某设备的手掌擦除（幂等）：清映射、按需恢复 EditingMode 与光标、提交擦除批次。
    /// 由 ScrollViewer 隧道抬指兜底调用——画布自己的 TouchUp 在触摸捕获转移后收不到。</summary>
    private void EndPalmEraseForDevice(int deviceId)
    {
        bool ended = false;
        if (_palmManualEraseDevices.Remove(deviceId, out var manualCanvas))
        {
            _palmManualEraseLastPoint.Remove(deviceId);
            ended = true;
            TryReleasePalmCanvas(manualCanvas);   // 手动路径不动 EditingMode（自绘模式由 ApplySelfDrawEditingMode 管理）
        }
        if (_palmNativeEraseDevices.Remove(deviceId, out var nativeCanvas))
        {
            ended = true;
            if (TryReleasePalmCanvas(nativeCanvas))
            {
                // 原生手掌擦除：先落账，再把 EditingMode 绑定接回（恢复工具同步）
                FlushEraserBatch();
                var modeProperty = InkCanvas.EditingModeProperty;
                var binding = BindingOperations.GetBindingExpression(nativeCanvas, modeProperty);
                if (binding != null)
                    BindingOperations.ClearBinding(nativeCanvas, modeProperty);
                nativeCanvas.EditingMode = _viewModel.InkTool.EditingMode;
                if (binding != null)
                    BindingOperations.SetBinding(nativeCanvas, modeProperty, binding.ParentBinding);
            }
        }
        _palmEraseDeviceWidths.Remove(deviceId);
        if (!ended)
            return;
        FlushEraserBatch();
        if (_palmEraseCanvases.Count == 0)
        {
            _palmEraseScreenSize = 0;   // 洞宽归零，光标按当前工具恢复
            _palmEraseDeviceWidths.Clear();
        }
        UpdateInkCursor();
        HidePalmEraserVisual(deviceId);
        if (_palmEraseCanvases.Count == 0)
            _palmVisualDevices.Clear();
    }

    /// <summary>该画布已无任何手掌在擦时移出擦除集合；返回是否真的移除。</summary>
    private bool TryReleasePalmCanvas(InkCanvas canvas)
    {
        bool stillPalm = _palmManualEraseDevices.Values.Any(v => ReferenceEquals(v, canvas))
                         || _palmNativeEraseDevices.ContainsValue(canvas);
        return !stillPalm && _palmEraseCanvases.Remove(canvas);
    }

    /// <summary>结束某画布上的全部手掌擦除设备（卸载/关闭自绘模式时用）。</summary>
    private void EndAllPalmEraseForCanvas(InkCanvas canvas)
    {
        foreach (var id in _palmManualEraseDevices.Where(kv => ReferenceEquals(kv.Value, canvas)).Select(kv => kv.Key).ToList())
            EndPalmEraseForDevice(id);
        foreach (var id in _palmNativeEraseDevices.Where(kv => ReferenceEquals(kv.Value, canvas)).Select(kv => kv.Key).ToList())
            EndPalmEraseForDevice(id);
    }

    /// <summary>沿 a→b 按擦除洞尺寸插值取点，交给 StrokeCollection.Erase 做面积擦（与 InkCanvas 面积擦同命中算法）。
    /// 插值步长取洞宽的 1/3，保证快速拖动不留缝。</summary>
    private static void ErasePalmSegment(InkCanvas canvas, Point a, Point b, double size)
        => EraserStrokes.EraseAreaSegment(canvas, a, b, size);

    /// <summary>双指手势期间彻底禁止擦除：WPF 的擦除命中测试器在落笔时锁定 EraserShape
    /// （EraserBehavior.StylusInputBegin），中途换形状对在途擦除无效；StrokeErasing 是命中回调里
    /// 真正删笔画之前的最后一道闸，Cancel 后笔画集合完全不动（含在途会话与手势中重新建立的会话）。</summary>
    private void PageCanvas_StrokeErasing(object? sender, InkCanvasStrokeErasingEventArgs e)
    {
        if (_inkGestureSuppressed)
            e.Cancel = true;
    }

    /// <summary>面积擦抬起（鼠标）：提交并复位擦除批处理。</summary>
    private void InkCanvas_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not InkCanvas inkCanvas || inkCanvas.DataContext is not PageModel)
            return;

        // 多指书写 + 橡皮：鼠标擦除会话抬手结束（释放鼠标捕获；仍悬停则恢复基础粗细悬停视觉）
        if (_multiEraserDevices.TryGetValue(MouseMultiEraserDeviceId, out var mouseDev)
            && ReferenceEquals(mouseDev.Canvas, inkCanvas) && e.StylusDevice == null)
        {
            EndMultiEraserDevice(MouseMultiEraserDeviceId);
            try { if (inkCanvas.IsMouseCaptured) inkCanvas.ReleaseMouseCapture(); } catch { }
            if (IsEraserVisualActive)
            {
                _eraserVisualPointerKind = EraserPointerKind.Mouse;
                _eraserVisualTouchId = null;
                ShowEraserVisual(inkCanvas, e.GetPosition(inkCanvas));
            }
        }

        // 智能擦鼠标会话抬手：结束会话并释放鼠标捕获（触控/笔提升的 MouseUp 不结束对应会话）
        if (_smartEraserSession != null && !_smartEraserPointerIsTouch
            && ReferenceEquals(_smartEraserCanvas, inkCanvas) && e.StylusDevice == null)
        {
            EndSmartEraser();
        }

        // 双指手势期间橡皮批处理只累积（结束时统一回滚）；中途提交会让手势末尾无批次可回补
        if (!(_inkGestureSuppressed && _viewModel.InkTool.ActiveTool == InkToolMode.Eraser))
            ScheduleEraserBatchFlush();
    }

    /// <summary>面积擦抬手（触摸/手写笔）：画板 Main_Grid_TouchUp 等价——提升的 MouseUp 时机不可靠，
    /// InkCanvas 收尾的 StrokesChanged 可能落在其后，必须显式调用同一提交入口。
    /// 手掌擦除中的画布另需先落账再把 EditingMode 绑定接回（恢复工具同步的唯一出口）。</summary>
    private void InkCanvas_TouchUp(object sender, TouchEventArgs e)
    {
        if (sender is not InkCanvas inkCanvas || inkCanvas.DataContext is not PageModel)
            return;

        EndSmartEraserTouchIfMatch(e.TouchDevice.Id);   // 智能擦触摸抬手兜底

        if (!(_inkGestureSuppressed && _viewModel.InkTool.ActiveTool == InkToolMode.Eraser))
            ScheduleEraserBatchFlush();   // 双指手势期间橡皮批处理只累积（结束时回滚），其余照旧提交

        EndPalmEraseForDevice(e.TouchDevice.Id);   // 画布能收到 Up 时照常清理（幂等兜底；主出口在 ScrollViewer 隧道）
    }

    /// <summary>手写笔抬手：TouchUp 只覆盖触摸，笔擦除必须在这里补提交（InkCanvas 会处理笔事件，故用 handledEventsToo 挂载）。
    /// 智能擦笔会话同时在此结束并释放手写笔捕获。</summary>
    private void PageCanvas_StylusUp(object? sender, StylusEventArgs e)
    {
        if (e.StylusDevice != null && _multiEraserDevices.ContainsKey(e.StylusDevice.Id))
        {
            EndMultiEraserDevice(e.StylusDevice.Id);   // 多指书写 + 橡皮：手写笔擦除设备抬手
            if (sender is InkCanvas multiCanvas && IsEraserVisualActive)
            {
                _eraserVisualPointerKind = EraserPointerKind.Pen;
                _eraserVisualTouchId = null;
                ShowEraserVisual(multiCanvas, e.GetPosition(multiCanvas));   // 抬笔后仍悬停：恢复基础粗细悬停视觉
            }
        }
        if (sender is InkCanvas canvas && _smartEraserSession != null && !_smartEraserPointerIsTouch
            && ReferenceEquals(_smartEraserCanvas, canvas))
        {
            EndSmartEraser();
        }
        ScheduleEraserBatchFlush();
    }

    /// <summary>手写笔落下：新的主输入开始 → 关闭上一手势的晚到提交窗口（手势抑制中不清，恢复还要用基线）。
    /// 智能擦模式下启动手写笔会话（仅笔，触摸来源由触摸入口处理）。</summary>
    private void PageCanvas_StylusDown(object? sender, StylusDownEventArgs e)
    {
        if (!_inkGestureSuppressed)
            CloseGestureCommitWindow();
        // 手写笔/触摸提升 Stylus 起笔后在画布上保持捕获：经过墨迹栏/弹出面板区域时仍路由到画布，不断开墨迹收集
        if (sender is InkCanvas captureCanvas && e.StylusDevice != null && ShouldCaptureCanvasInputForInk)
        {
            try { captureCanvas.CaptureStylus(); } catch { }
        }
        if (sender is InkCanvas canvas && e.StylusDevice != null
            && e.StylusDevice.TabletDevice?.Type != TabletDeviceType.Touch)
        {
            if (IsMultiFingerManualEraser && !_inkGestureSuppressed)
            {
                // 多指书写 + 橡皮：手写笔作为多设备手动擦除引擎的一个设备
                HideEraserVisual();   // 隐藏悬停单视觉并清指针来源：按下期间由多设备引擎的独立视觉显示
                _eraserVisualPointerKind = EraserPointerKind.None;
                _eraserVisualTouchId = null;
                if (!_multiEraserDevices.ContainsKey(e.StylusDevice.Id))
                {
                    StartMultiEraserDevice(e.StylusDevice.Id, canvas, e.GetPosition(canvas), isPalm: false);
                    if (_multiEraserDevices.ContainsKey(e.StylusDevice.Id))
                    {
                        try { canvas.CaptureStylus(); } catch { }
                    }
                }
            }
            else if (IsSmartEraserActive && !_inkGestureSuppressed && _smartEraserSession == null)
            {
                StartSmartEraser(canvas, e.GetPosition(canvas), EraserPointerKind.Pen);
                if (_smartEraserSession != null)
                {
                    try { canvas.CaptureStylus(); } catch { }
                }
            }
            else if (IsEraserVisualActive && _smartEraserSession == null)
            {
                // 面积擦：笔接触时更新视觉位置（擦除本身仍由原生 EraseByPoint 处理）
                _eraserVisualPointerKind = EraserPointerKind.Pen;
                ShowEraserVisual(canvas, e.GetPosition(canvas));
            }
        }
    }

    /// <summary>把擦除批处理提交延迟到 Background：PreviewMouseUp/TouchUp 早于 InkCanvas 收尾，
    /// 收尾补发的 StrokesChanged 必须在提交前完成，否则批处理会滞留并被下一次双指手势回滚。</summary>
    private void ScheduleEraserBatchFlush()
    {
        if (_eraserFlushQueued)
            return;
        _eraserFlushQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _eraserFlushQueued = false;
            // 多指橡皮中途抬一指：还有其他设备在擦则不落账（由最后抬起的 EndMultiEraserDevice 统一 Flush）
            if (!(_inkGestureSuppressed && _viewModel.InkTool.ActiveTool == InkToolMode.Eraser)
                && _multiEraserDevices.Count == 0)
                FlushEraserBatch();
        }));
    }

    /// <summary>关闭"手势结束后的晚到提交窗口"：新手输入按下时调用，清掉上一手势的基线。</summary>
    private void CloseGestureCommitWindow()
    {
        _gestureEndedCommitWindow = false;
        _suppressedStrokeBase.Clear();
    }

    /// <summary>累加器存在即无条件提交并复位（画板 inkCanvas_MouseUp L258-266 逐行等价）。</summary>
    private void FlushEraserBatch()
    {
        if (ReplacedStroke != null || AddedStroke != null)
        {
            _viewModel.InkTool.TimeMachine.CommitStrokeEraseHistory(ReplacedStroke!, AddedStroke!, _eraseTargetStrokes);
            AddedStroke = null;
            ReplacedStroke = null;
            _eraseTargetStrokes = null;
            _eraseBatchSerial = 0;   // 批次已落账：后续手势不可能再回滚它
            if (_dirtyThumbPages.Count > 0)
                RestartThumbInkRefreshTimer();   // 擦除手势结束：启动 500ms 刷新（脏页可能含擦除前的其他页）
        }
    }

    /// <summary>双指手势成立时回滚本触摸的橡皮批处理（CodeInput 门，不入撤销历史）：
    /// 橡皮工具 + 双指缩放不应留下任何擦除痕迹（含第 1 指先落的窗口）。仅橡皮工具批处理，手掌擦除批处理不回滚。</summary>
    private void RevertEraserBatchForGesture()
    {
        if (_viewModel.InkTool.ActiveTool != InkToolMode.Eraser
            || _eraseTargetStrokes == null || (ReplacedStroke == null && AddedStroke == null))
            return;
        // 批次在本手势第一指落下前就已存在（笔擦除未及时提交等遗留）：只提交，绝不回滚，防"擦掉的全回来"
        if (_eraseBatchSerial != 0 && _eraseBatchSerial == _gestureEraseBaseSerial)
        {
            FlushEraserBatch();
            return;
        }
        ConsoleLog.Write("橡皮", $"双指手势回滚: 原笔画={ReplacedStroke?.Count ?? 0}, 片段={AddedStroke?.Count ?? 0}");
        var savedCommitType = _currentCommitType;
        _currentCommitType = CommitReason.CodeInput;
        try
        {
            // 逐笔成员校验后再动集合：手掌/大触点横扫会把上一轮拆出的片段再次擦掉（已移出集合但仍留在
            // AddedStroke 里），直接 Remove(AddedStroke) 会对死片段抛"正在移除的笔画在当前集合中不存在"（error.log 实测）。
            if (AddedStroke is { Count: > 0 })
            {
                var alive = new StrokeCollection();
                foreach (var s in AddedStroke)
                    if (_eraseTargetStrokes.Contains(s)) alive.Add(s);
                if (alive.Count > 0)
                    _eraseTargetStrokes.Remove(alive);   // 先撤还活着的拆分片段
            }
            if (ReplacedStroke is { Count: > 0 })
            {
                var missing = new StrokeCollection();
                foreach (var s in ReplacedStroke)
                    if (!_eraseTargetStrokes.Contains(s)) missing.Add(s);
                if (missing.Count > 0)
                    _eraseTargetStrokes.Add(missing);    // 再回补已移除的原笔画
            }
        }
        finally
        {
            _currentCommitType = savedCommitType;
            AddedStroke = null;
            ReplacedStroke = null;
            _eraseTargetStrokes = null;
            _eraseBatchSerial = 0;
        }
    }

    /// <summary>页面笔画变更（画板 MW_TimeMachine.StrokesOnStrokesChanged 逐行等价：UserInput / Clear / ShapeRecognition）：
    /// 回放门在最顶（CodeInput 等价，必须在批处理分支之前）；面积擦平铺累加器；绘制逐事件提交；墨迹纠正合成单条历史。</summary>
    private void PageStrokes_StrokesChanged(object? sender, StrokeCollectionChangedEventArgs e)
    {
        if (sender is not StrokeCollection strokes || !_trackedStrokePages.ContainsKey(strokes))
            return;
        // 抬笔/擦除/纠正/撤销回放全部标脏（置于回放门之前，去抖吸收中间态；D3）
        int changedPage = _trackedStrokePages[strokes];
        MarkPdfDirty(changedPage);
        // 缩略图墨迹同步刷新（与标脏同位：回放门之前，书写/擦除/撤销/重做全覆盖）。
        // 独立于 InkStore：自动保存关闭（MarkPdfDirty 早退）时缩略图照样刷新。
        _dirtyThumbPages.Add(changedPage);
        RestartThumbInkRefreshTimer();
        // 选择撤销追踪：笔画级事件订阅（画板 StrokesOnStrokesChanged L216-229 等价，须在回放门之前登记，
        // 回放期间的 Added/Removed 也要完成订阅簿记）
        foreach (var stroke in e.Removed)
        {
            stroke.StylusPointsChanged -= Stroke_StylusPointsChanged;
            stroke.StylusPointsReplaced -= Stroke_StylusPointsReplaced;
            stroke.DrawingAttributesChanged -= Stroke_DrawingAttributesChanged;
            StrokeInitialHistory.Remove(stroke);
            _strokePage.Remove(stroke);
        }
        foreach (var stroke in e.Added)
        {
            stroke.StylusPointsChanged += Stroke_StylusPointsChanged;
            stroke.StylusPointsReplaced += Stroke_StylusPointsReplaced;
            stroke.DrawingAttributesChanged += Stroke_DrawingAttributesChanged;
            StrokeInitialHistory[stroke] = stroke.StylusPoints.Clone();
            _strokePage[stroke] = _trackedStrokePages[strokes];
        }
        if (_currentCommitType == CommitReason.CodeInput || _currentCommitType == CommitReason.ShapeDrawing)
            return;   // 画板 L228 等价：回放门 + 形状预览门

        // 面积擦：原笔 Removed + 拆分 Added 都记入平铺累加器，MouseUp/TouchUp 统一提交（画板 L229-236 等价）；
        // 手掌擦除虽在书写模式下触发，但同样是 EraseByPoint 拆分，必须走同一累加器否则撤销错乱。
        // 手掌擦除期间纯新增（其他手指完成的一笔）不算擦除，落到下方按 UserInput 正常提交，避免写入被混进擦除历史。
        bool eraserTool = _viewModel.InkTool.ActiveTool == InkToolMode.Eraser;
        bool palmErasing = _palmEraseCanvases.Count > 0;
        if ((e.Added.Count != 0 || e.Removed.Count != 0)
            && (eraserTool || (palmErasing && e.Removed.Count != 0)))
        {
            if (AddedStroke == null && ReplacedStroke == null)
                _eraseBatchSerial = ++_eraseBatchSerialSeq;   // 新批次出生：记序号，供手势判定"是否本手势产生"
            AddedStroke ??= new StrokeCollection();
            ReplacedStroke ??= new StrokeCollection();
            _eraseTargetStrokes ??= strokes;
            AddedStroke.Add(e.Added);
            ReplacedStroke.Add(e.Removed);
            // 擦除事件不启动刷新计时、只掐停在跑的：擦除事件稀疏（擦空白处无事件），靠事件去抖会全程周期重渲染；
            // 改由 FlushEraserBatch 在手势结束统一启动（上方顶部标脏保留，脏页不丢）
            _thumbInkTimer?.Stop();
            return;
        }

        if (e.Added.Count != 0)
        {
            if (_currentCommitType == CommitReason.ShapeRecognition)
            {
                // 墨迹纠正：移除（暂存 ReplacedStroke）+ 添加（生成图形）合成一条 ShapeRecognition 历史（画板 L239-244 等价）
                _viewModel.InkTool.TimeMachine.CommitStrokeShapeHistory(_shapeRecognitionReplaced!, e.Added, strokes);
                _shapeRecognitionReplaced = null;
            }
            else
            {
                _viewModel.InkTool.TimeMachine.CommitStrokeUserInputHistory(e.Added, strokes);
            }
        }
        else if (e.Removed.Count != 0)
        {
            if (_currentCommitType == CommitReason.ShapeRecognition)
            {
                _shapeRecognitionReplaced = e.Removed;   // 等随后的 Added 一起提交（画板 L254-257 等价）
                return;
            }
            _viewModel.InkTool.TimeMachine.CommitStrokeEraseHistory(e.Removed, targetStrokes: strokes);
        }
    }

    // ══ 墨迹持久化：标脏去抖 / 恢复 / 关闭 flush ══

    /// <summary>标脏一页 PDF 墨迹（300ms 去抖后写库；无库不标）。</summary>
    private void MarkPdfDirty(int page)
    {
        if (_viewModel.InkStore == null || page < 0 || page >= _viewModel.Pages.Count)
            return;
        _dirtyPdfPages.Add(page);
        RestartInkSaveTimer();
    }

    /// <summary>重启 300ms 去抖（连续书写合并为一次序列化）。</summary>
    private void RestartInkSaveTimer()
    {
        _inkSaveTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _inkSaveTimer.Stop();
        _inkSaveTimer.Tick -= OnInkSaveTick;
        _inkSaveTimer.Tick += OnInkSaveTick;
        _inkSaveTimer.Start();
    }

    /// <summary>去抖到点：UI 线程同步序列化脏页/画板当前槽位并入队（SQL 后台任务链执行）。</summary>
    private void OnInkSaveTick(object? sender, EventArgs e)
    {
        _inkSaveTimer!.Stop();
        var store = _viewModel.InkStore;
        if (store == null)
        {
            _dirtyPdfPages.Clear();
            _dirtyBoardInk = false;
            return;
        }
        foreach (var page in _dirtyPdfPages)
            store.SavePage(page, _viewModel.Pages[page].Strokes);   // UI 线程同步序列化（D2）
        _dirtyPdfPages.Clear();
        if (_dirtyBoardInk)
        {
            _dirtyBoardInk = false;
            Board.PersistCurrentSlot();   // 当前槽位↔当前画布配对恒正确（D4）
        }
    }

    /// <summary>重启缩略图墨迹刷新的 500ms 去抖（连续书写/擦除合并为一次重渲染）。</summary>
    private void RestartThumbInkRefreshTimer()
    {
        _thumbInkTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _thumbInkTimer.Stop();
        _thumbInkTimer.Tick -= OnThumbInkTick;
        _thumbInkTimer.Tick += OnThumbInkTick;
        _thumbInkTimer.Start();
    }

    /// <summary>去抖到点：把脏页交给 VM 逐页失效缓存并重渲染缩略图（后台合成含墨迹）。</summary>
    private void OnThumbInkTick(object? sender, EventArgs e)
    {
        _thumbInkTimer!.Stop();
        if (_dirtyThumbPages.Count == 0)
            return;
        var pages = _dirtyThumbPages.ToArray();   // RefreshThumbnailInk 可能间接触发新标脏，先快照再清
        _dirtyThumbPages.Clear();
        foreach (var page in pages)
            _viewModel.RefreshThumbnailInk(page);
    }

    /// <summary>文档打开恢复（DocumentOpened 订阅）：PDF 页墨迹 + 画板槽位/页签；恢复内容不进撤销历史（D7）。
    /// 单条 BLOB 损坏仅记日志跳过，不阻塞打开（对齐 InkStore 容错风格）。
    /// InkSerializer 必须 UI 线程 → 按 8ms 时间片分帧，片间让帧避免 ProgressRing 动画冻结。</summary>
    private async Task RestoreInkData(InkRestoreData data)
    {
        try
        {
            // 菜单/缩略图状态回读：先按「默认选项」复位防继承上一文档，再按键覆盖（无库文档 viewState 为空 → 全走默认值）
            _viewModel.IsThumbnailPanelVisible = _viewModel.Settings.DefaultPdfThumbnailOpen;
            if (data.ViewState.TryGetValue("pdf_thumbnail_open", out var thumbStr))
                _viewModel.IsThumbnailPanelVisible = thumbStr == "1";
            if (_viewModel.IsThumbnailPanelVisible)
                ThumbnailPanelHost?.UpdateLayout();   // 动画前布局预热（防 ActualWidth=0 滑入静默无操作）
            InkBar.ApplyShapePinned(data.ViewState.TryGetValue("pdf_shape_pinned", out var pinStr)
                ? pinStr == "1"
                : _viewModel.Settings.DefaultPdfShapePinned);
            InkBar.RestoreMenuControlsFromVm();   // 墨迹菜单 UI 回填（页签/滑块/多指/亮暗系，VM 已由 ApplyDocumentMenuState 装入）

            var prev = _currentCommitType;
            _currentCommitType = CommitReason.CodeInput;   // 回放门：恢复不记入撤销历史
            try
            {
                var sw = Stopwatch.StartNew();
                long lastSlice = 0;
                foreach (var (index, bytes) in data.PageInks)
                {
                    if (index < 0 || index >= _viewModel.Pages.Count)
                        continue;
                    // 恢复可能早于 InkCanvas_Loaded 不触发 StrokesChanged → 显式标脏（与事件标脏同集合去重），去抖后统一刷新缩略图
                    _dirtyThumbPages.Add(index);
                    try
                    {
                        var strokes = InkStoreService.Deserialize(bytes);
                        _viewModel.Pages[index].Strokes.Add(strokes);
                        // 早于 InkCanvas_Loaded 的笔画不触发 StrokesChanged → 手动补齐与 add 循环同款笔画级簿记
                        foreach (var stroke in strokes)
                        {
                            stroke.StylusPointsChanged += Stroke_StylusPointsChanged;
                            stroke.StylusPointsReplaced += Stroke_StylusPointsReplaced;
                            stroke.DrawingAttributesChanged += Stroke_DrawingAttributesChanged;
                            StrokeInitialHistory[stroke] = stroke.StylusPoints.Clone();
                            _strokePage[stroke] = index;
                        }
                    }
                    catch (Exception ex)
                    {
                        App.Log($"RestoreInkData p{index}", ex);   // 单条 BLOB 损坏：跳过该页，其余页/画板继续
                    }

                    if (sw.ElapsedMilliseconds - lastSlice >= InkRestoreSliceMs)
                    {
                        await Dispatcher.Yield(DispatcherPriority.Background);   // 让 Render 帧跑（圆圈动画）
                        lastSlice = sw.ElapsedMilliseconds;
                    }
                }
            }
            finally { _currentCommitType = prev; }

            // UInk Media 导入的 PDF 页图片恢复（JSON 记录 → PageModel.Images）；已挂载页同步重建图片子元素
            if (data.PageImages != null && data.PageImages.Count > 0)
            {
                foreach (var (index, bytes) in data.PageImages)
                {
                    if (index < 0 || index >= _viewModel.Pages.Count) continue;
                    try
                    {
                        var records = JsonSerializer.Deserialize<List<PageImageRecord>>(bytes);
                        if (records == null || records.Count == 0) continue;
                        var page = _viewModel.Pages[index];
                        page.Images.Clear();
                        page.Images.AddRange(records);
                    }
                    catch (Exception ex)
                    {
                        App.Log($"RestoreInkData images p{index}", ex);
                    }
                }
                foreach (var canvas in _pageInkCanvases)
                    if (canvas.DataContext is PageModel pm && data.PageImages.ContainsKey(pm.PageIndex))
                        AttachPageImages(canvas, pm);
            }

            RestartThumbInkRefreshTimer();   // 恢复完成后统一触发缩略图墨迹刷新（含未触发 StrokesChanged 的页）

            Board.LoadPersistedBoard(data.BoardSlots, data.BoardImages, data.ViewState);
            Board.ApplyDocumentMenuState(data.ViewState);   // 画板菜单记忆回读（调色盘/手势/图形置顶）
        }
        catch (Exception ex)
        {
            App.Log("RestoreInkData", ex);   // 恢复失败不阻塞打开（墨迹缺失可接受，读写错误不可接受）
        }
        _dirtyPdfPages.Clear();
        _dirtyBoardInk = false;
    }

    /// <summary>构造侧车 db 的 view_state 全量表（显示位置 + 菜单记忆；整表替换，必须每次全量写）。
    /// 关闭流程与「旋转」按钮即时持久化共用同一份键集合。</summary>
    private Dictionary<string, string> BuildViewState()
    {
        var (bc, bt) = Board.GetBoardPageState();
        var s = _viewModel.Settings;
        var bs = BoardView.Settings;
        var values = new Dictionary<string, string>
        {
            ["pdf_zoom"] = _viewModel.ZoomLevel.ToString(CultureInfo.InvariantCulture),
            ["pdf_offset"] = (_pdfScrollViewer?.VerticalOffset ?? 0).ToString(CultureInfo.InvariantCulture),
            // 垂直位置按比例存（跨缩放/视口稳定）；无可滚动距离时记 -1
            ["pdf_offset_ratio"] = _pdfScrollViewer is { ScrollableHeight: > 1 } vsv
                ? (vsv.VerticalOffset / vsv.ScrollableHeight).ToString(CultureInfo.InvariantCulture)
                : "-1",
            // 水平位置按比例存（跨窗口尺寸稳定）；页面适配视口宽度时记为 -1（打开时居中）
            ["pdf_hoffset"] = _pdfScrollViewer is { ScrollableWidth: > 0.5 } hsv
                ? (hsv.HorizontalOffset / hsv.ScrollableWidth).ToString(CultureInfo.InvariantCulture)
                : "-1",
            ["pdf_page"] = _viewModel.CurrentPage.ToString(CultureInfo.InvariantCulture),
            ["board_current"] = bc.ToString(CultureInfo.InvariantCulture),
            ["board_total"] = bt.ToString(CultureInfo.InvariantCulture),
            // ── PDF 侧调色盘/橡皮菜单记忆 ──
            ["pdf_ink_type"] = s.InkType.ToString(CultureInfo.InvariantCulture),
            ["pdf_pen_color"] = s.PenColor.ToString(CultureInfo.InvariantCulture),
            ["pdf_pen_width"] = s.PenWidth.ToString(CultureInfo.InvariantCulture),
            ["pdf_hl_color"] = s.HighlighterColor.ToString(CultureInfo.InvariantCulture),
            ["pdf_hl_width"] = s.HighlighterWidth.ToString(CultureInfo.InvariantCulture),
            ["pdf_laser_color"] = s.LaserColor.ToString(CultureInfo.InvariantCulture),
            ["pdf_laser_width"] = s.LaserWidth.ToString(CultureInfo.InvariantCulture),
            ["pdf_ink_alpha"] = s.InkAlpha.ToString(CultureInfo.InvariantCulture),
            ["pdf_pen_custom_color"] = s.CustomPenColor,
            ["pdf_multi_finger"] = s.IsMultiFingerInkEnabled ? "1" : "0",
            ["pdf_eraser_size"] = s.EraserSizeSetting.ToString(CultureInfo.InvariantCulture),
            ["pdf_eraser_mode"] = s.EraserModeSetting.ToString(CultureInfo.InvariantCulture),
            ["pdf_eraser_sensitivity"] = s.EraserSensitivitySetting.ToString(CultureInfo.InvariantCulture),
            ["pdf_eraser_bystroke"] = s.EraserModeSetting == 2 ? "1" : "0",
            ["pdf_shape_pinned"] = InkBar.ShapePanelPinned ? "1" : "0",
            ["pdf_thumbnail_open"] = _viewModel.IsThumbnailPanelVisible ? "1" : "0",
            // ── 画板调色盘/手势菜单记忆 ──
            ["board_pen_kind"] = bs.Canvas.LastPenKind.ToString(CultureInfo.InvariantCulture),
            ["board_pen_color"] = bs.Canvas.PenColor.ToString(CultureInfo.InvariantCulture),
            ["board_pen_width"] = bs.Canvas.PenWidth.ToString(CultureInfo.InvariantCulture),
            ["board_hl_color"] = bs.Canvas.HighlighterColor.ToString(CultureInfo.InvariantCulture),
            ["board_hl_width"] = bs.Canvas.HighlighterWidth.ToString(CultureInfo.InvariantCulture),
            ["board_laser_color"] = bs.Canvas.LaserColor.ToString(CultureInfo.InvariantCulture),
            ["board_laser_width"] = bs.Canvas.LaserWidth.ToString(CultureInfo.InvariantCulture),
            ["board_ink_width"] = bs.Canvas.InkWidth.ToString(CultureInfo.InvariantCulture),
            ["board_ink_alpha"] = bs.Canvas.InkAlpha.ToString(CultureInfo.InvariantCulture),
            ["board_custom_color"] = bs.Canvas.CustomPenColor,
            ["board_gesture_multi"] = bs.Gesture.IsEnableMultiTouchMode ? "1" : "0",
            ["board_gesture_zoom"] = bs.Gesture.IsEnableTwoFingerZoom ? "1" : "0",
            ["board_gesture_pan"] = bs.Gesture.IsEnableTwoFingerTranslate ? "1" : "0",
            ["board_gesture_rotate"] = bs.Gesture.IsEnableTwoFingerRotation ? "1" : "0",
            ["board_eraser_size"] = bs.Canvas.EraserSizeSetting.ToString(CultureInfo.InvariantCulture),
            ["board_eraser_mode"] = bs.Canvas.EraserModeSetting.ToString(CultureInfo.InvariantCulture),
            ["board_eraser_sensitivity"] = bs.Canvas.EraserSensitivitySetting.ToString(CultureInfo.InvariantCulture),
            ["board_eraser_bystroke"] = bs.Canvas.EraserModeSetting == 2 ? "1" : "0",
            ["board_shape_pinned"] = Board.ShapePanelPinned ? "1" : "0",
        };

        // 逐页旋转态：键 pdf_rot_{0-based页索引}，仅非 0 写入
        foreach (var page in _viewModel.Pages)
        {
            if (page.Rotation != 0)
                values[$"pdf_rot_{page.PageIndex}"] = page.Rotation.ToString(CultureInfo.InvariantCulture);
        }
        return values;
    }

    /// <summary>立即把视图状态写入侧车 db（旋转按钮需要即时持久化；无库时不写）。</summary>
    private void SaveViewStateNow()
    {
        var store = _viewModel.InkStore;
        if (store == null)
            return;
        store.SaveViewState(BuildViewState());
    }

    /// <summary>关闭/切换文档兜底保存（DocumentClosing 订阅 + OnClosed 调用；InkStoreService.Dispose 有守卫，重入安全）。</summary>
    private void FlushInkStore()
    {
        _inkSaveTimer?.Stop();
        _thumbInkTimer?.Stop();             // 切换/关闭文档：丢弃旧文档的缩略图刷新去抖，防跨文档误刷
        _dirtyThumbPages.Clear();
        var store = _viewModel.InkStore;
        if (store == null)
        {
            _dirtyPdfPages.Clear();
            _dirtyBoardInk = false;
            return;
        }

        // ① 显示位置（ZoomLevel / 滚动偏移 / 当前页 / 画板页签）+ 菜单记忆（整表替换：必须全量写，
        //    漏键会被 DELETE 清掉；被迁字段已 JsonIgnore 不入 Settings.json）
        store.SaveViewState(BuildViewState());
        var (_, bt) = Board.GetBoardPageState();
        store.TrimBoardSlots(bt);   // 清陈旧槽位（任务链排在 SaveViewState 之后，D9）

        // ② 去抖窗口内未及写入的墨迹（画布此刻即最终态）
        foreach (var page in _dirtyPdfPages)
            if (page >= 0 && page < _viewModel.Pages.Count)
                store.SavePage(page, _viewModel.Pages[page].Strokes);
        _dirtyPdfPages.Clear();
        _dirtyBoardInk = false;
        Board.PersistCurrentSlot();   // 画板模式中直接关闭窗口的兜底（内部判 currentMode==1）

        // ③ 排空 + WAL checkpoint + 关库
        store.Flush();
        store.Dispose();
    }

    protected override void OnClosed(EventArgs e)
    {
        FlushInkStore();   // 未走 GoHome/切换的直接关闭（含画板模式中关闭）
        _inkSaveTimer?.Stop();
        // 退出自动安装：开关开启且有已下载更新 → /VERYSILENT 后台安装（不显示窗口、不重启；
        // 实例等待/防多开归 .iss；「立即更新」启动过安装器则跳过，避免二次安装；
        // 其他实例已通过命名互斥体接管安装时也跳过，防止抢跑 /VERYSILENT）
        try
        {
            var s = _viewModel.Settings;
            bool autoCheck = s.IsAutoCheckUpdate;
            bool launched = UpdateService.InstallLaunched;
            bool claimedOther = UpdateService.IsInstallClaimedByOther();
            bool pending = UpdateService.HasPendingInstall(s);
            ConsoleLog.Write("应用更新", $"退出安装判定: 自动更新={autoCheck}, 已启动安装={launched}, 他方接管={claimedOther}, 待装={pending}");
            if (autoCheck && !launched && !claimedOther && pending)
                UpdateService.StartInstall(UpdateService.GetSetupPath(), restart: false);
        }
        catch (Exception ex)
        {
            App.Log("Update.ExitInstall", ex);
        }
        InkRenderThread.Shutdown();   // 关闭独立湿墨渲染线程（异步，不阻塞退出）
        _viewModel.Dispose();
        base.OnClosed(e);
    }

    // ═══ 二级子菜单（文件 → 导入/导出）：鼠标不在父项、子菜单、两者间通道区域时自动关闭 ═══
    private DispatcherTimer? _subMenuWatchTimer;   // 二级子菜单鼠标离开检测（父项/子项/中间通道外自动关闭）
    private MenuItem? _subMenuParent;              // 当前打开的二级子菜单父项

    private void SubMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item)
            return;
        _subMenuParent = item;
        _subMenuWatchTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _subMenuWatchTimer.Tick -= SubMenuWatchTimer_Tick;
        _subMenuWatchTimer.Tick += SubMenuWatchTimer_Tick;
        _subMenuWatchTimer.Start();
    }

    private void SubMenu_SubmenuClosed(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(_subMenuParent, sender))
        {
            _subMenuParent = null;
            _subMenuWatchTimer?.Stop();
        }
    }

    private void SubMenuWatchTimer_Tick(object? sender, EventArgs e)
    {
        var item = _subMenuParent;
        if (item == null || !item.IsSubmenuOpen || !item.IsLoaded)
        {
            _subMenuWatchTimer?.Stop();
            return;
        }

        // 鼠标屏幕坐标
        Point mouseScreen = item.PointToScreen(Mouse.GetPosition(item));

        // 父项命中矩形（4px 容差）
        Rect parentRect = GetElementScreenRect(item);
        parentRect.Inflate(4, 4);
        if (parentRect.Contains(mouseScreen))
            return;

        // 子菜单命中矩形（4px 容差）
        Rect subRect = Rect.Empty;
        if (item.Template.FindName("PART_Popup", item) is Popup { IsOpen: true, Child: FrameworkElement child } && child.IsLoaded)
        {
            Rect subHit = GetElementScreenRect(child);
            subRect = subHit;
            subHit.Inflate(4, 4);
            if (subHit.Contains(mouseScreen))
                return;
        }

        // 父项到子菜单之间的通道：水平为父项右边缘到子菜单左边缘，垂直覆盖两者
        if (!subRect.IsEmpty && subRect.Left >= parentRect.Right - 4)
        {
            var corridor = new Rect(
                parentRect.Right,
                Math.Min(parentRect.Top, subRect.Top),
                Math.Max(0, subRect.Left - parentRect.Right),
                Math.Max(parentRect.Bottom, subRect.Bottom) - Math.Min(parentRect.Top, subRect.Top));
            if (corridor.Contains(mouseScreen))
                return;
        }

        item.IsSubmenuOpen = false;
    }

    private static Rect GetElementScreenRect(FrameworkElement element)
    {
        // 两个角点都走 PointToScreen 转换（屏幕坐标与 DIP 可能不同比例，不能直接加 ActualWidth/Height）
        Point topLeft = element.PointToScreen(new Point(0, 0));
        Point bottomRight = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
        return new Rect(topLeft, bottomRight);
    }
}
