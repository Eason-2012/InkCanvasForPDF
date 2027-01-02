using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Input.StylusPlugIns;
using System.Windows.Media;
using System.Windows.Threading;

namespace InkCanvasForPDF.Services;

/// <summary>时间笔锋的一个采样点（笔线程写入、UI 线程读取，两者都须持有控制器锁）。</summary>
internal struct TimePressureSample
{
    public double X;   // 页面坐标（与 Stroke 同一空间，外层整层 ScaleTransform 负责屏幕缩放）
    public double Y;
    public double T;   // 相对落笔时刻的毫秒数
    public double P;   // 硬件压力（鼠标/触摸恒 0.5）
}

/// <summary>时间笔锋输入插件：在笔线程按包采集「坐标 + 时间戳 + 硬件压力」写入控制器带锁缓冲。
/// 按 stylus 设备 id 路由到各自会话——多设备（手掌/第二触点/多指）互不串样。
/// 采集设备由控制器判定：时间笔锋/硬笔屏蔽（主设备）或多指自绘（全部设备）。
/// 触摸提升到 Stylus 时，同一批里会周期性夹带已处理过的帧内历史点，由 AppendSamples 逐点判重拒绝。</summary>
internal sealed class TimePressurePlugIn : StylusPlugIn
{
    private readonly TimePressureController _controller;
    private readonly Dictionary<int, int> _active = new();   // 落笔中的全部设备（含未采集）→ tabletDeviceId

    public TimePressurePlugIn(TimePressureController controller) => _controller = controller;

    protected override void OnStylusDown(RawStylusInput rawStylusInput)
    {
        int id = rawStylusInput.StylusDeviceId;
        if (_active.ContainsKey(id))
        {
            // 同一设备号再次落笔 = 上一次的抬笔事件丢失（会话僵死、叠加层湿墨常驻）：
            // 先丢弃旧会话再开新笔，避免旧湿墨跟着粗细/颜色变化且无法撤销。
            _controller.AbortStroke(id);
            _active.Remove(id);
        }
        _active[id] = rawStylusInput.TabletDeviceId;
        // 画板工具栏等上层 UI 遮挡区：只登记不采集（按钮点击照常，但不在画布上出湿墨/提交干墨）
        StylusPointCollection downPoints = rawStylusInput.GetStylusPoints();
        if (downPoints.Count > 0 && _controller.IsPointBlocked(downPoints[0].X, downPoints[0].Y))
            return;
        // 未接收集的设备（多指书写关闭时的第二触点/手掌）只登记、不采集——绝不写入他人会话
        if (!_controller.ShouldCollect(id, rawStylusInput.TabletDeviceId))
            return;
        _controller.BeginStroke(id, rawStylusInput.TabletDeviceId);
        _controller.AppendSamples(id, rawStylusInput.GetStylusPoints());
    }

    protected override void OnStylusMove(RawStylusInput rawStylusInput)
    {
        int id = rawStylusInput.StylusDeviceId;
        if (!_active.ContainsKey(id) || !_controller.HasSession(id))
            return;   // 只处理本设备自己的会话
        _controller.AppendSamples(id, rawStylusInput.GetStylusPoints());
    }

    protected override void OnStylusUp(RawStylusInput rawStylusInput)
    {
        int id = rawStylusInput.StylusDeviceId;
        if (!_active.TryGetValue(id, out int tabletId))
            return;
        if (_controller.HasSession(id))
        {
            _controller.AppendSamples(id, rawStylusInput.GetStylusPoints());
            _controller.MarkStrokeUp(id);   // 记录真实抬笔时刻（定格时间基准），必须在 NotifyWhenProcessed 之前
        }
        // 抬笔后在 UI 线程补最后一帧 / 提交自绘笔画（未采集设备也要通知，用于清主设备标记）
        rawStylusInput.NotifyWhenProcessed(new DeviceUpInfo(id, tabletId));
    }

    protected override void OnStylusUpProcessed(object? callbackData, bool targetVerified)
    {
        if (callbackData is not DeviceUpInfo info)
            return;
        _active.Remove(info.DeviceId);
        _controller.OnDeviceUpProcessed(info.DeviceId, info.TabletDeviceId);
    }

    private sealed record DeviceUpInfo(int DeviceId, int TabletDeviceId);
}

/// <summary>时间笔锋叠加层：承载「已定型段」（追加式，每段只画一次）与「生长段」（每帧重绘）两层视觉。
/// 每个 stylus 设备一组独立视觉层（多指/手掌互不覆盖）；不参与命中测试以免挡住墨迹交互。
/// 双模式宿主：默认 HostVisual + 渲染线程 VisualTarget（所有层操作只在渲染线程执行，脱离 UI 线程）；
/// 独立渲染线程不可用时回退为 UI 线程直接承载 ContainerVisual（等价旧行为）。</summary>
public sealed class TimePressureOverlay : FrameworkElement
{
    private readonly Dispatcher _uiDispatcher = Dispatcher.CurrentDispatcher;
    private readonly Dictionary<int, SessionLayer> _layers = new();
    private readonly Dictionary<long, SessionLayer> _laserLayers = new();   // 激光笔迹层（整条淡出，独立于设备会话层）
    private readonly ContainerVisual _uiRoot = new();              // UI 线程半透明（荧光笔）湿墨层（与干墨同 MediaContext，同帧原子切换）
    private readonly Dictionary<int, SessionLayer> _uiLayers = new();   // 仅 UI 线程访问
    private ContainerVisual? _root;
    private HostVisual? _hostVisual;
    private VisualTarget? _visualTarget;
    private Dispatcher? _renderThreadDispatcher;
    private volatile bool _attached;
    private bool _useRenderThread;
    private int _generation;

    /// <summary>单个设备的视觉层：容器 + 生长视觉 + 已定型视觉列表（生长层永远在同类已定型段之上）。</summary>
    internal sealed class SessionLayer
    {
        internal readonly ContainerVisual Root = new();
        internal readonly DrawingVisual Growing = new();
        internal readonly List<DrawingVisual> Committed = new();
    }

    public TimePressureOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;   // 湿墨裁剪到本页：InkCanvas 自身 ClipToBounds=true 会裁干墨，叠加层若不裁，越界湿墨会盖到相邻页面（松手后随清空消失，形成"跨画布又消失"的假象）
        AddVisualChild(_uiRoot);
    }

    protected override int VisualChildrenCount
    {
        get
        {
            int count = 1;   // _uiRoot 始终存在
            if (_hostVisual != null || (!_useRenderThread && _root != null))
                count++;
            return count;
        }
    }

    protected override Visual GetVisualChild(int index)
    {
        if (index == 0)
            return _uiRoot;
        bool hasMain = _hostVisual != null || (!_useRenderThread && _root != null);
        if (index == 1 && hasMain)
            return _hostVisual != null ? _hostVisual : _root!;
        throw new ArgumentOutOfRangeException(nameof(index));
    }

    /// <summary>跟随宿主铺满页面（默认 MeasureOverride 返回 0，会让 Auto 尺寸的宿主量不出高度）。</summary>
    protected override Size MeasureOverride(Size availableSize)
        => new(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
               double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);

    /// <summary>UI 线程 Dispatcher（宿主事件/收笔回调投递用）。</summary>
    internal Dispatcher UiDispatcher => _uiDispatcher;

    /// <summary>渲染执行线程的 Dispatcher：独立渲染线程模式为渲染线程；回退模式为 UI 线程。</summary>
    internal Dispatcher RenderDispatcher
        => _useRenderThread && _renderThreadDispatcher != null ? _renderThreadDispatcher : _uiDispatcher;

    internal bool IsAttached => _attached;

    /// <summary>挂载渲染宿主（仅 UI 线程，幂等）：优先独立渲染线程 + HostVisual/VisualTarget，失败回退 UI 线程。</summary>
    internal void Attach()
    {
        if (_attached)
            return;
        _attached = true;
        int gen = Interlocked.Increment(ref _generation);
        if (InkRenderThread.TryGetDispatcher(out var d))
        {
            _useRenderThread = true;
            _renderThreadDispatcher = d;
            var host = new HostVisual { Opacity = 1 };
            _hostVisual = host;
            AddVisualChild(host);
            InvalidateMeasure();
            InkRenderThread.Post(() =>
            {
                try
                {
                    if (!_attached || Volatile.Read(ref _generation) != gen)
                        return;
                    _root = new ContainerVisual();
                    _visualTarget = new VisualTarget(host);
                    _visualTarget.RootVisual = _root;
                }
                catch (Exception ex)
                {
                    App.Log("TimePressureRender", ex);
                }
            });
            return;
        }

        // 回退：渲染线程不可用 → 沿用旧路径在 UI 线程承载视觉树
        _useRenderThread = false;
        _renderThreadDispatcher = null;
        _root = new ContainerVisual { Opacity = 1 };
        AddVisualChild(_root);
        InvalidateMeasure();
    }

    /// <summary>卸载渲染宿主（仅 UI 线程，幂等）：渲染线程释放 VisualTarget 并清层；回退模式移除 UI 视觉。</summary>
    internal void Detach()
    {
        if (!_attached)
            return;
        _attached = false;
        Interlocked.Increment(ref _generation);
        if (_useRenderThread)
        {
            var host = _hostVisual;
            InkRenderThread.Post(() =>
            {
                try
                {
                    _visualTarget?.Dispose();
                    _visualTarget = null;
                    _root = null;
                    _layers.Clear();
                    _laserLayers.Clear();
                }
                catch (Exception ex)
                {
                    App.Log("TimePressureRender", ex);
                }
            });
            if (host != null)
                RemoveVisualChild(host);
            _hostVisual = null;
        }
        else
        {
            _layers.Clear();
            _laserLayers.Clear();
            var root = _root;
            _root = null;
            if (root != null)
                RemoveVisualChild(root);
        }
        InvalidateMeasure();
    }

    /// <summary>把渲染动作投递到渲染执行线程（独立渲染线程 Send / 回退 UI Normal）；Detach 后的旧动作按代次丢弃。</summary>
    internal void RunOnRender(Action action)
    {
        int gen = Volatile.Read(ref _generation);
        if (_useRenderThread && _renderThreadDispatcher != null)
        {
            InkRenderThread.Post(() =>
            {
                if (!_attached || Volatile.Read(ref _generation) != gen)
                    return;
                action();
            });
            return;
        }
        _uiDispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            try
            {
                if (!_attached || Volatile.Read(ref _generation) != gen)
                    return;
                action();
            }
            catch (Exception ex)
            {
                App.Log("TimePressureRender", ex);
            }
        }));
    }

    /// <summary>显示/隐藏整个湿墨视觉（仅 UI 线程操作；非 UI 线程自动投递）。
    /// 干墨提交与隐藏在同一 UI 线程调用栈、同一渲染帧生效，避免跨 MediaContext 清层不同步造成空白/重叠闪烁。</summary>
    internal void SetDisplayVisible(bool visible)
    {
        if (!_uiDispatcher.CheckAccess())
        {
            _uiDispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => SetDisplayVisible(visible)));
            return;
        }
        if (_useRenderThread)
        {
            if (_hostVisual != null)
                _hostVisual.Opacity = visible ? 1 : 0;
        }
        else
        {
            if (_root != null)
                _root.Opacity = visible ? 1 : 0;
        }
    }

    /// <summary>不校验 Attach 代次的渲染线程清理投递（Detach 释放资源时用）。</summary>
    internal void PostRenderCleanup(Action action)
    {
        if (_useRenderThread && _renderThreadDispatcher != null)
        {
            InkRenderThread.Post(action);
            return;
        }
        _uiDispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                App.Log("TimePressureRender", ex);
            }
        }));
    }

    /// <summary>为设备建立（或重建）视觉层：同 id 的旧层先移除，避免残留（仅渲染线程调用）。</summary>
    internal SessionLayer? AddSessionLayer(int deviceId)
    {
        if (_root == null)
            return null;
        RemoveSessionLayer(deviceId);
        var layer = new SessionLayer();
        layer.Root.Children.Add(layer.Growing);
        _root.Children.Add(layer.Root);
        _layers[deviceId] = layer;
        return layer;
    }

    /// <summary>移除设备的视觉层（原地清空，不增删其他层；仅渲染线程调用）。</summary>
    internal void RemoveSessionLayer(int deviceId)
    {
        if (!_layers.Remove(deviceId, out var layer))
            return;
        _root?.Children.Remove(layer.Root);
        ClearLayer(layer);
    }

    /// <summary>为一条激光笔迹建立独立视觉层（仅渲染线程调用）。</summary>
    internal SessionLayer? AddLaserLayer(long laserId)
    {
        if (_root == null)
            return null;
        RemoveLaserLayer(laserId);
        var layer = new SessionLayer();
        layer.Root.Children.Add(layer.Growing);
        _root.Children.Add(layer.Root);
        _laserLayers[laserId] = layer;
        return layer;
    }

    /// <summary>移除一条激光笔迹的视觉层（仅渲染线程调用）。</summary>
    internal void RemoveLaserLayer(long laserId)
    {
        if (!_laserLayers.Remove(laserId, out var layer))
            return;
        _root?.Children.Remove(layer.Root);
        ClearLayer(layer);
    }

    /// <summary>把设备会话层原样转交给激光淡出列表（不移除视觉树，仅换键；仅渲染线程调用）。</summary>
    internal SessionLayer? MoveSessionLayerToLaser(int deviceId, long laserId)
    {
        if (!_layers.Remove(deviceId, out var layer))
            return null;
        if (_laserLayers.ContainsKey(laserId))
            RemoveLaserLayer(laserId);
        _laserLayers[laserId] = layer;
        return layer;
    }

    /// <summary>清空全部激光笔迹视觉层（仅渲染线程调用）。</summary>
    internal void ClearLaserLayers()
    {
        foreach (long laserId in new List<long>(_laserLayers.Keys))
            RemoveLaserLayer(laserId);
    }

    /// <summary>追加一个用于承载「已定型段」的视觉（插在生长层之下，保证生长段永远在最上；仅渲染线程调用）。</summary>
    internal DrawingVisual AddCommittedVisual(SessionLayer layer)
    {
        var visual = new DrawingVisual();
        layer.Root.Children.Insert(layer.Root.Children.Count - 1, visual);
        layer.Committed.Add(visual);
        return visual;
    }

    /// <summary>打开该设备生长层的绘制上下文（每帧调用会清空并重绘生长段；仅渲染线程调用）。</summary>
    internal DrawingContext OpenGrowing(SessionLayer layer) => layer.Growing.RenderOpen();

    /// <summary>为设备建立（或重建）UI 线程半透明湿墨层（仅 UI 线程调用；与渲染线程的 _layers 隔离）。</summary>
    internal SessionLayer? AddUiSessionLayer(int deviceId)
    {
        RemoveUiSessionLayer(deviceId);
        var layer = new SessionLayer();
        layer.Root.Children.Add(layer.Growing);
        _uiRoot.Children.Add(layer.Root);
        _uiLayers[deviceId] = layer;
        return layer;
    }

    /// <summary>移除设备的 UI 线程半透明湿墨层（仅 UI 线程调用）。</summary>
    internal void RemoveUiSessionLayer(int deviceId)
    {
        if (!_uiLayers.Remove(deviceId, out var layer))
            return;
        _uiRoot.Children.Remove(layer.Root);
        ClearLayer(layer);
    }

    /// <summary>清空全部 UI 线程半透明湿墨层（Detach 用）。</summary>
    internal void ClearUiLayers()
    {
        foreach (var deviceId in new List<int>(_uiLayers.Keys))
            RemoveUiSessionLayer(deviceId);
    }

    /// <summary>清空全部设备的内容（投递到渲染线程原地清空，不增删视觉树，避免布局抖动）。</summary>
    public void Clear() => RunOnRender(ClearCore);

    private void ClearCore()
    {
        foreach (var deviceId in new List<int>(_layers.Keys))
            RemoveSessionLayer(deviceId);
        ClearLaserLayers();
    }

    private static void ClearLayer(SessionLayer layer)
    {
        foreach (var visual in layer.Committed)
        {
            layer.Root.Children.Remove(visual);
            visual.RenderOpen().Close();
        }
        layer.Committed.Clear();
        layer.Growing.RenderOpen().Close();
    }
}

/// <summary>时间笔锋的自定义动态渲染器：武装状态下不调用 base（屏蔽 InkCanvas 默认湿墨，改由叠加层按时间生长绘制）。
/// 未武装时原样放行。</summary>
internal sealed class TimePressureDynamicRenderer : DynamicRenderer
{
    private readonly TimePressureController _controller;

    public TimePressureDynamicRenderer(TimePressureController controller) => _controller = controller;

    protected override void OnDraw(DrawingContext drawingContext, StylusPointCollection stylusPoints, Geometry geometry, Brush fillBrush)
    {
        if (_controller.CollectArmed || _controller.ShieldArmed || _controller.LaserArmed)
            return;
        // 落点在画板工具栏等上层 UI 遮挡区内：不画默认湿墨（防点击按钮时画布落墨）
        if (stylusPoints.Count > 0 && _controller.IsPointBlocked(stylusPoints[0].X, stylusPoints[0].Y))
            return;
        base.OnDraw(drawingContext, stylusPoints, geometry, fillBrush);
    }
}

/// <summary>激光笔迹快照（页面/画布坐标）：供宿主写入撤销历史与重做重显。</summary>
public sealed class LaserStrokeSnapshot
{
    public long LaserId;
    public StylusPointCollection Points = new();
    public Color Color;
    public double Width;
}

/// <summary>时间笔锋控制器（每个画布一个）：按 stylus 设备分会话——采集点在笔线程写入、
/// UI 线程按帧渲染生长动画、抬笔时把各点定格压力写回 Stroke 或自建 Stroke 交宿主入集合。</summary>
public sealed class TimePressureController
{
    private const double TipWidthPx = 0;      // 实验：起始/末端最低宽度 = 精确 0（原 0.1；用户实测对比收笔末端形态）
    private const int CommitOverlap = 1;      // 提交段向前重叠的点数：折线几何逐段确定，重叠区两次绘制完全重合，1 点即可保证段间路径连续
    private const int CommitBatchPoints = 64; // 攒批提交阈值：成熟点攒够该数量才追加一个 committed 视觉（长笔画视觉数 ≈ 总点数/64，而非 ≈ 帧数）

    /// <summary>自绘笔画标记：宿主据此外键从 Stroke 取回 stylus 设备 id（供定格/清场）。</summary>
    public static readonly Guid SelfDrawnDeviceGuid = new("7B0A7E4C-6B2A-4E1F-9E0C-3B1F2C5A8D41");

    /// <summary>墨迹点长满时长（ms）：由设置「时间笔锋墨迹点长满时间」驱动（MainWindow 同步），数字越大笔锋越明显。</summary>
    public double GrowMs { get; set; } = 50.0;

    private readonly InkCanvas _canvas;
    private readonly TimePressureOverlay _overlay = new();
    private readonly Dispatcher _uiDispatcher = Dispatcher.CurrentDispatcher;
    private readonly object _sync = new();
    private readonly Dictionary<int, DeviceSession> _sessions = new();
    private readonly HashSet<int> _downDevices = new();   // 当前落笔中的设备（含未采集），用于认主
    private readonly Dictionary<int, bool> _stylusTablets = new();   // tabletDeviceId → 是否数位笔（缓存）

    // 渲染上下文：只在 RenderDispatcher 线程访问（独立渲染线程，或回退模式的 UI 线程）
    private readonly Dictionary<int, RenderSessionState> _renderSessions = new();
    private DispatcherTimer? _frameTimer;
    private int _renderRequested;
    private WetRenderConfig? _renderConfig;

    // 激光笔淡出状态（只在 RenderDispatcher 线程访问）
    private sealed class LaserLayerState
    {
        public long LaserId;
        public TimePressureOverlay.SessionLayer Layer = null!;
        public LaserStrokeSnapshot? Snapshot;   // 淡出消失时入撤销栈的快照
        public bool NoCommit;                   // 撤销/重做回放恢复的层：消失时不再重复入撤销栈
    }
    private readonly Dictionary<long, LaserLayerState> _laserLayers = new();
    private long _laserLastActivityMs;
    private int _laserLayerCount;   // 仅渲染线程写、任意线程 Volatile.Read

    // 半透明（荧光笔）湿墨：UI 线程渲染上下文（与干墨同一 UI MediaContext，抬笔同帧原子切换）
    private readonly Dictionary<int, UiRenderSession> _uiSessions = new();
    private DispatcherTimer? _uiFrameTimer;
    private int _uiRenderRequested;
    private int _uiSessionCount;   // 仅 UI 线程增减，其他线程 Volatile.Read

    private int _primaryDeviceId = -1;        // InkCanvas 原生收墨的那支（首个落笔设备）
    private int _frozenPrimaryDeviceId = -1;  // 双指手势冻结时刻的主设备（定格清场后恢复用）
    private long _sessionToken;               // 会话令牌自增（锁内）
    private volatile bool _collectArmed;      // 时间笔锋（主设备）武装
    private volatile bool _shieldArmed;       // 硬笔 0/1 屏蔽压感（主设备）武装
    private volatile bool _laserArmed;        // 激光笔武装（只画叠加层、不提交干墨、抬手整条淡出）
    private long _laserIdSeq;                 // 激光笔迹 id 自增
    private volatile bool _selfDrawAllDevices;// 全部设备由叠加层自绘（多指书写/多触摸）
    private volatile Rect[]? _inputBlockRects; // 上层 UI 遮挡区（画板工具栏等，inkCanvas 坐标）：落点命中不采湿墨/不画湿墨

    /// <summary>设置上层 UI 遮挡区（UI 线程整体替换不可变数组，笔/渲染线程只读）。</summary>
    public void SetInputBlockRects(Rect[]? rects) => _inputBlockRects = rects;

    /// <summary>该点是否落在上层 UI 遮挡区（如画板工具栏）：命中则不建会话、不画湿墨，避免点击按钮时画布落墨。</summary>
    public bool IsPointBlocked(double x, double y)
    {
        Rect[]? rects = _inputBlockRects;
        if (rects == null)
            return false;
        for (int i = 0; i < rects.Length; i++)
        {
            if (rects[i].Contains(x, y))
                return true;
        }
        return false;
    }

    /// <summary>湿墨渲染配置快照（UI 线程写入、渲染线程读取；不可变对象整体替换，避免跨线程读画布 DA）。</summary>
    private sealed class WetRenderConfig
    {
        public double GrowMs = 50.0;
        public bool PressureEnabled = true;
        public bool HighlighterPressureEnabled;
        public double DisplayScale = 1.0;
        public double WetWidth = 1.0;
        public bool IsHighlighter;
        public DrawingAttributes WetAttributes = new();
    }

    /// <summary>单设备会话（笔线程采集、UI 线程收笔/定格，采集字段改动均持锁）。</summary>
    private sealed class DeviceSession
    {
        public int DeviceId;
        public int TabletDeviceId;
        public readonly List<TimePressureSample> Samples = new();
        public readonly Stopwatch Clock = new();
        public double UpElapsedMs;      // 0 = 未收到抬笔
        public double LastBatchEndMs;
        public readonly HashSet<(double X, double Y, float P)> Received = new();   // 已接受的输入点（判重用）
        public double LastSampleElapsedMs;   // 最近一次收点时刻（僵死判定用：有它才说明会话仍在收点）
        public bool InProgress;
        public bool Frozen;             // 停止收点（保留已采样本）：双指手势保留墨迹时由宿主置位
        public bool Translucent;   // 会话开始时的笔刷是否半透明（荧光笔）：交接必须同帧隐藏湿墨，避免两层 alpha 叠加发亮
        public bool Laser;   // 激光笔会话：只画叠加层、抬笔不提交干墨、整条淡出
        public long LaserId; // 激光笔迹 id（撤销/重做按 id 定位可见层）
        public long Token;   // 会话令牌：延迟清理只在令牌仍匹配时生效，防误杀同设备的下一笔
    }

    /// <summary>渲染线程会话状态（仅 RenderDispatcher 线程访问）：视觉层 + 已提交边界 + 半透明标记 + 湿墨属性。</summary>
    private sealed class RenderSessionState
    {
        public int DeviceId;
        public long Token;
        public DeviceSession Session = null!;   // 会话对象引用：EndSession 移除字典后仍保留采样/抬笔时刻，供末帧定格渲染
        public TimePressureOverlay.SessionLayer Layer = null!;
        public int CommittedBoundary;   // 已提交（冻结进 committed 层）的采样下标（不含）
        public bool Translucent;        // 半透明笔（荧光笔）：不做分批提交，避免接缝处重复绘制导致 alpha 叠加圆点
        public bool Laser;              // 激光笔：整笔重绘（含阴影）且不攒批
        public long LaserId;
        public bool Ended;              // 会话已结束：末帧已按抬笔时刻定格，不再随活时钟逐帧重绘
        public DrawingAttributes? WetAttributes;
        public DrawingAttributes? WetSource;   // WetAttributes 克隆自哪个配置 DA（引用变化时刷新）
    }

    /// <summary>半透明（荧光笔）会话的 UI 线程渲染状态（仅 UI 线程访问）。</summary>
    private sealed class UiRenderSession
    {
        public int DeviceId;
        public long Token;
        public DeviceSession Session = null!;
        public TimePressureOverlay.SessionLayer Layer = null!;
        public DrawingAttributes? WetAttributes;
        public DrawingAttributes? WetSource;   // WetAttributes 克隆自哪个配置 DA（引用变化时刷新）
    }

    public TimePressureController(InkCanvas canvas)
    {
        _canvas = canvas;
        SyncWetAttributes();
    }

    /// <summary>挂载渲染宿主（UI 线程，幂等）：由宿主在把 Overlay 挂入视觉树后调用。</summary>
    public void AttachOverlay()
    {
        _overlay.Attach();
        _overlay.RunOnRender(EnsureFrameClock);
    }

    /// <summary>卸载渲染宿主（UI 线程，幂等）：清会话与渲染线程视觉并释放 VisualTarget。</summary>
    public void DetachOverlay()
    {
        AbortStroke();
        _overlay.SetDisplayVisible(false);
        _uiSessions.Clear();
        _uiSessionCount = 0;
        StopUiFrameClock();
        _overlay.ClearUiLayers();
        _overlay.PostRenderCleanup(() =>
        {
            _renderSessions.Clear();
            _laserLayers.Clear();
            Volatile.Write(ref _laserLayerCount, 0);
            _overlay.ClearLaserLayers();
            StopFrameClock();
        });
        _overlay.Detach();
    }

    /// <summary>UI 线程同步湿墨渲染所需的配置/画布 DA 快照（颜色/粗细/样式/缩放变化时由宿主调用）。
    /// source 非空时用调用方给的最新 DA（PDF 换色时页面绑定可能晚于通知更新，直接传 VM 的 DrawingAttributes）。</summary>
    public void SyncWetAttributes(DrawingAttributes? source = null)
    {
        var da = source ?? _canvas.DefaultDrawingAttributes;
        var wet = da.Clone();
        wet.FitToCurve = false;
        Volatile.Write(ref _renderConfig, new WetRenderConfig
        {
            GrowMs = GrowMs,
            PressureEnabled = PressureEnabled,
            HighlighterPressureEnabled = HighlighterPressureEnabled,
            DisplayScale = DisplayScale,
            WetWidth = da.Width,
            IsHighlighter = da.IsHighlighter,
            WetAttributes = wet,
        });
    }

    public TimePressureOverlay Overlay => _overlay;

    public bool CollectArmed => _collectArmed;

    public bool ShieldArmed => _shieldArmed;

    public bool LaserArmed => _laserArmed;

    /// <summary>激光笔迹整批淡出消失事件（UI 线程）：本次一起消失的多笔快照合并为一组，宿主据此写入一条撤销历史。</summary>
    public event Action<List<LaserStrokeSnapshot>>? LaserStrokesVanished;

    /// <summary>激光笔武装：叠加层绘制激光视觉、不提交干墨；失去武装时中止在绘并清除全部激光层。</summary>
    public void SetLaserArmed(bool armed)
    {
        if (_laserArmed == armed)
            return;
        _laserArmed = armed;
        lock (_sync)
        {
            _downDevices.Clear();
            _primaryDeviceId = -1;
        }
        if (!armed)
        {
            AbortStroke();
            ClearLaserStrokes();
        }
    }

    /// <summary>全部设备都由叠加层绘制并自提交（多指书写/多触摸）；关闭时主设备仍走原生命中管线。</summary>
    public bool SelfDrawAllDevices
    {
        get => _selfDrawAllDevices;
        set
        {
            if (_selfDrawAllDevices == value)
                return;
            _selfDrawAllDevices = value;
            if (value)
                RefreshTabletTypes();   // 定格时按平板类型兜底匹配会话
            else
                AbortStroke();          // 切到橡皮/选择/形状：丢弃在绘会话与叠加层湿墨，防残留被提交
        }
    }

    /// <summary>预扫描平板类型（必须在 UI 线程）：定格兜底时区分数位笔与触摸设备。</summary>
    public void RefreshTabletTypes()
    {
        try
        {
            foreach (TabletDevice tablet in Tablet.TabletDevices)
            {
                lock (_sync)
                    _stylusTablets[tablet.Id] = tablet.Type == TabletDeviceType.Stylus;
            }
        }
        catch
        {
            // 平板服务不可用时保持既有缓存（未知按触摸处理）
        }
    }

    /// <summary>页面缩放（外层整层 ScaleTransform），用于把「屏幕针尖宽度」换算回页面坐标。</summary>
    public double DisplayScale { get; set; } = 1.0;

    /// <summary>「启用压感」开关：关闭时时间笔锋的封顶压力统一为 0.5（与既有归一语义一致）。</summary>
    public bool PressureEnabled { get; set; } = true;

    /// <summary>「荧光笔启用压力感应」开关：关闭（默认）时荧光笔湿墨封顶压力恒 0.5（等粗），开启时吃硬件压力。</summary>
    public bool HighlighterPressureEnabled { get; set; }

    /// <summary>「墨迹过短关闭笔锋」阈值（px，页面坐标）：折线总长度小于该值的笔画抬笔后逐帧补长至终宽；0 = 关闭（默认 1px）。</summary>
    public double ShortInkLengthPx { get; set; } = 1.0;

    /// <summary>自绘笔画提交事件（UI 线程）：宿主 Add 到 Strokes 并走既有收笔处理（笔锋改写/墨迹纠正/撤销）。</summary>
    public event Action<Stroke, int>? StrokeReady;

    /// <summary>会话结束（UI 线程）：任何原因（正常抬笔/中断/超时补收笔）清场后触发，宿主据此移除同设备残留预览视觉。</summary>
    public event Action<int>? SessionEnded;

    /// <summary>由 UI 线程在「时间笔锋 + 画笔模式 + 非荧光笔」条件变化时同步；失去武装即中断全部会话。</summary>
    public void SetCollectArmed(bool armed)
    {
        if (_collectArmed == armed)
            return;
        _collectArmed = armed;
        lock (_sync)
        {
            _downDevices.Clear();       // 武装切换 = 工具上下文已变：旧的"落笔中"登记不可信，清掉防残留设备毒化新主设备
            _primaryDeviceId = -1;
        }
        if (!armed)
            AbortStroke();
    }

    /// <summary>屏蔽模式（0/1 笔锋 + 硬笔）：屏蔽默认湿墨、叠加层等宽自绘（无生长动画），
    /// 抬笔由 StrokeCollected 清场（干墨笔锋改写照常）；失去武装即中断全部会话。</summary>
    public void SetShieldArmed(bool armed)
    {
        if (_shieldArmed == armed)
            return;
        _shieldArmed = armed;
        lock (_sync)
        {
            _downDevices.Clear();       // 同上：切换武装状态时丢弃落笔中登记
            _primaryDeviceId = -1;
        }
        if (!armed)
            AbortStroke();
    }

    /// <summary>中断全部会话（模式切换/画布卸载/第 2 指停墨等多入口调用）。</summary>
    public void AbortStroke()
    {
        List<int> ids;
        lock (_sync)
        {
            ids = new List<int>(_sessions.Keys);
            _primaryDeviceId = -1;
            _downDevices.Clear();
        }
        foreach (var id in ids)
            EndSession(id);
    }

    /// <summary>停墨保留重建用：结束会话并清空湿墨，但保留主设备身份与落笔设备集合
    /// （双指手势中第一指仍未抬起，第二指不得被误认成主设备开始新的湿墨采集）。
    /// 定格（FreezeFinalize）内部会 EndSession 并把主设备清成 -1，故优先用冻结时刻记下的主设备。</summary>
    public void AbortStrokeKeepPrimary()
    {
        List<int> ids;
        int primary;
        lock (_sync)
        {
            ids = new List<int>(_sessions.Keys);
            primary = _frozenPrimaryDeviceId != -1 ? _frozenPrimaryDeviceId : _primaryDeviceId;
            _frozenPrimaryDeviceId = -1;
        }
        foreach (var id in ids)
            EndSession(id);
        lock (_sync)
        {
            if (primary != -1)
                _primaryDeviceId = primary;   // EndSession 会把它清成 -1：这里恢复，第二指仍不是主设备
        }
    }

    /// <summary>中断指定设备的会话（手掌擦除等：只丢弃该设备的湿墨，不影响其他手指）。</summary>
    public void AbortStroke(int deviceId)
    {
        lock (_sync)
        {
            // 被丢弃的设备不再具备主设备资格：否则它若先落笔（如手掌），主设备身份会被占住，
            // 真正书写的设备永远采集不到湿墨（抬笔丢失时更会长期残留）
            _downDevices.Remove(deviceId);
            if (_primaryDeviceId == deviceId)
                _primaryDeviceId = -1;
        }
        EndSession(deviceId);
    }

    /// <summary>停止全部会话继续收点，但保留已采样本与叠加层湿墨（供随后的收笔定格）。
    /// 双指手势中断笔画但保留这一笔时调用；与 <see cref="AbortStroke()"/> 的区别只在"不销毁会话"。</summary>
    public void FreezeCollectAll()
    {
        lock (_sync)
        {
            _frozenPrimaryDeviceId = _primaryDeviceId;   // 定格内 EndSession 会清主设备，这里留底给 AbortStrokeKeepPrimary 恢复
            foreach (var session in _sessions.Values)
                session.Frozen = true;
        }
    }

    /// <summary>指定设备当前是否有在绘会话（画板宿主据此跳过 StrokeVisual 自绘）。</summary>
    public bool HasSession(int deviceId)
    {
        lock (_sync)
            return _sessions.TryGetValue(deviceId, out var session) && session.InProgress;
    }

    /// <summary>清掉指定设备的会话与视觉（幂等；宿主在收笔处理后调用）。</summary>
    public void EndStroke(int deviceId) => EndSession(deviceId);

    /// <summary>清除不在 activeDeviceIds 中的残留落笔登记/主设备身份（含其残留会话）：
    /// 抬笔事件丢失会让旧设备长期占据 _downDevices/_primaryDeviceId，后续真正书写的设备永远不被采集
    /// （叠加层无湿墨 + 干墨无会话未改写）。新手势第一指落下（前一接触已全部抬起）时调用。</summary>
    public void PurgeDevicesExcept(IReadOnlyCollection<int> activeDeviceIds)
    {
        List<int> stale = new();
        lock (_sync)
        {
            if (_downDevices.Count == 0 && _primaryDeviceId == -1 && _sessions.Count == 0)
                return;
            foreach (int id in _downDevices)
                if (!activeDeviceIds.Contains(id))
                    stale.Add(id);
            foreach (int id in stale)
                _downDevices.Remove(id);
            if (_primaryDeviceId != -1 && !activeDeviceIds.Contains(_primaryDeviceId))
                _primaryDeviceId = -1;
            foreach (int id in _sessions.Keys)
                if (!activeDeviceIds.Contains(id) && !stale.Contains(id))
                    stale.Add(id);
        }
        foreach (int id in stale)
            EndSession(id);
    }

    /// <summary>仅在"该设备有会话、从未收到抬笔，且已经一段时间没有新采样"时结束。
    /// 捕获丢失（LostStylusCapture）在多触摸/切 EditingMode 时会瞬时触发，正在书写的会话仍有持续采样，
    /// 不能当成抬笔丢失杀掉，否则湿墨丢失、退回等宽预览（落笔即最终粗细）。</summary>
    public void AbortStrokeIfPending(int deviceId, double minIdleMs = 700)
    {
        lock (_sync)
        {
            if (!_sessions.TryGetValue(deviceId, out var session) || session.UpElapsedMs > 0)
                return;
            if (session.Frozen)
                return;   // 双指手势保留中：样本要留给重建后的定格
            if (session.Clock.Elapsed.TotalMilliseconds - session.LastSampleElapsedMs < minIdleMs)
                return;   // 仍在收点：不是僵死会话
        }
        EndSession(deviceId);
    }

    // ───────────────────────────── 采集入口 ─────────────────────────────

    /// <summary>该设备是否归叠加层采集渲染。全部自绘模式（多指书写/多触摸，宿主已关原生命中管线）下所有设备都采集；
    /// 其余模式只采主设备（InkCanvas 原生收墨的那支）。</summary>
    internal bool ShouldCollect(int deviceId, int tabletDeviceId)
    {
        lock (_sync)
        {
            // 未武装（橡皮/选择等工具）时绝不登记：落笔在这里被记成"主设备"后，若抬笔事件丢失，
            // 该设备会一直占据 _downDevices/_primaryDeviceId，切回墨迹后新笔被判为非主设备 →
            // 不采集、叠加层不画，而 DynamicRenderer 又屏蔽默认湿墨 → 湿墨全空（切鼠标再切回才恢复）。
            if (!_selfDrawAllDevices && !_collectArmed && !_shieldArmed && !_laserArmed)
                return false;
            _downDevices.Add(deviceId);
            // 主设备 = 当前落笔中的第一支（InkCanvas 原生收墨的那支）。上一支已抬起则改认本支，
            // 保证连续快速落笔都能拿到"主设备"身份（不影响尚未定格的上一条笔画：定格按 id 取会话）。
            if (_primaryDeviceId == -1 || !_downDevices.Contains(_primaryDeviceId))
                _primaryDeviceId = deviceId;
            if (_selfDrawAllDevices)
                return true;
            return deviceId == _primaryDeviceId;
        }
    }

    internal void BeginStroke(int deviceId, int tabletDeviceId)
    {
        var config = Volatile.Read(ref _renderConfig);
        bool laser = _laserArmed;
        bool translucent = !laser && config != null && config.WetAttributes.Color.A < 255;
        var session = new DeviceSession
        {
            DeviceId = deviceId,
            TabletDeviceId = tabletDeviceId,
            InProgress = true,
            Translucent = translucent,
            Laser = laser,
            LaserId = laser ? Interlocked.Increment(ref _laserIdSeq) : 0,
        };
        lock (_sync)
        {
            session.Token = ++_sessionToken;
            _sessions[deviceId] = session;   // 同设备重复落笔：旧会话被替换（视觉层在 Begin*RenderSession 内重建）
            session.Clock.Restart();
        }
        if (translucent)
        {
            // 半透明笔（荧光笔）：走 UI 线程渲染层（与干墨同一 UI MediaContext，抬笔同帧原子切换）
            _uiDispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => BeginUiRenderSession(deviceId, session.Token, config)));
        }
        else
        {
            // 直接投递渲染线程建层并画首帧：不再经 UI 线程排队（UI 忙时首帧延迟高）
            _overlay.RunOnRender(() => BeginRenderSession(deviceId, session.Token, config));
        }
    }

    internal void AppendSamples(int deviceId, StylusPointCollection points)
    {
        if (points == null || points.Count == 0)
            return;
        lock (_sync)
        {
            if (!_sessions.TryGetValue(deviceId, out var session) || !session.InProgress)
                return;
            if (session.Frozen)
                return;   // 已停收点（双指手势保留墨迹）：拒绝后续采样，已有样本留给收笔定格

            // 批内逐点分摊时间戳：输入管线会成批递交采样（收笔减速段/抬笔包常合并），
            // 若批内所有点共用同一时刻，点龄相同 → 定格压力相同 → 末端宽度平台收不到针尖。
            // 按批内累计空间距离比例分摊到 [上一批时刻, 本批时刻]：批内点距极不均匀
            // （急停密集、甩笔稀疏），按序号均分会让点龄与真实书写进度错位，
            // 宽度变化集中在错误位置 → 沿笔画出现无规律忽粗忽细。
            double tEnd = session.Clock.Elapsed.TotalMilliseconds;
            double tStart = session.LastBatchEndMs;
            if (tEnd <= tStart)
                tEnd = tStart + 0.01;   // 同批同刻兜底：保持每点时间戳严格递增

            // 批内点可能"最新在前"（触摸提升的批）：用几何连续性定起点，避免这一批被画成往回的一段。
            bool reverse = false;
            if (session.Samples.Count > 0 && points.Count >= 2)
            {
                var tail = session.Samples[^1];
                double dFirst = Dist(points[0].X, points[0].Y, tail.X, tail.Y);
                double dLast = Dist(points[points.Count - 1].X, points[points.Count - 1].Y, tail.X, tail.Y);
                reverse = dFirst > dLast;
            }

            var clean = new List<(double X, double Y, float P)>(points.Count);
            for (int bi = 0; bi < points.Count; bi++)
            {
                var point = points[reverse ? points.Count - 1 - bi : bi];
                var key = (point.X, point.Y, point.PressureFactor);
                if (!session.Received.Add(key))
                    continue;   // 已收过的帧内历史回放点：与原生 InkCanvas 一样拒绝；新点照收（含回放批里夹带的新点）
                clean.Add((point.X, point.Y, point.PressureFactor));
            }
            int n = clean.Count;
            if (n == 0)
                return;

            // 总距离（页面坐标欧氏距离；全批重合点时退回序号均分）
            double total = 0;
            for (int i = 1; i < n; i++)
            {
                double dx = clean[i].X - clean[i - 1].X;
                double dy = clean[i].Y - clean[i - 1].Y;
                total += Math.Sqrt(dx * dx + dy * dy);
            }
            bool byDistance = total > 1e-9;
            double cum = 0;
            double tPrev = tStart;
            for (int i = 0; i < n; i++)
            {
                if (i > 0)
                {
                    double dx = clean[i].X - clean[i - 1].X;
                    double dy = clean[i].Y - clean[i - 1].Y;
                    cum += Math.Sqrt(dx * dx + dy * dy);
                }
                double frac = byDistance ? cum / total : (double)(i + 1) / n;
                double t = tStart + (tEnd - tStart) * frac;
                if (t <= tPrev)
                    t = tPrev + 1e-3;   // 严格递增兜底（批内重合/等距点同刻）
                tPrev = t;
                session.Samples.Add(new TimePressureSample { X = clean[i].X, Y = clean[i].Y, T = t, P = clean[i].P });
            }
            // 记实际末点时刻（非 tEnd）：兜底超调时仍保证跨批严格单调；正常末点 frac=1 → tPrev==tEnd
            session.LastBatchEndMs = tPrev;
            session.LastSampleElapsedMs = tPrev;   // 僵死判定：仍在持续收点的会话不允许被捕获丢失误杀
        }
        RequestRender();
    }

    private static double Dist(double x1, double y1, double x2, double y2)
    {
        double dx = x1 - x2;
        double dy = y1 - y2;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>记录抬笔包到达时刻（笔线程 OnStylusUp 调用，紧跟真实物理抬笔）。
    /// 定格必须以该时刻为"现在"——若用 UI 线程 StrokeCollected 的执行时刻，
    /// 墨水管线延迟（30~100ms+）会灌大末点点龄，导致快速甩笔也定格成全宽圆点。</summary>
    internal void MarkStrokeUp(int deviceId)
    {
        lock (_sync)
        {
            if (_sessions.TryGetValue(deviceId, out var session) && session.InProgress)
                session.UpElapsedMs = session.Clock.Elapsed.TotalMilliseconds;
        }
    }

    /// <summary>抬笔处理（UI 线程，OnStylusUpProcessed 调用）：自绘设备提交笔画；主设备（原生收墨）只补最后一帧。</summary>
    internal void OnDeviceUpProcessed(int deviceId, int tabletDeviceId)
    {
        long laserToken = -1;
        lock (_sync)
        {
            _downDevices.Remove(deviceId);
            if (_sessions.TryGetValue(deviceId, out var ls) && ls.Laser)
                laserToken = ls.Token;
        }
        if (laserToken != -1)
        {
            FinalizeLaserStroke(deviceId, laserToken);
            return;
        }
        if (ShouldCommitOnUp(deviceId, tabletDeviceId))
        {
            CommitSelfDrawnStroke(deviceId);
            return;
        }
        long token;
        lock (_sync)
            token = _sessions.TryGetValue(deviceId, out var session) ? session.Token : -1;
        _overlay.RunOnRender(() => RenderSessionIfToken(deviceId, token, useUpTime: true));
        // 原生收墨设备：会话要留到随后的 StrokeCollected（case 3 的 FreezeFinalize 还要读采样）；
        // 干墨渲染上屏后再清湿墨（ContextIdle 低于 Render 优先级），避免湿墨先消失闪一帧。
        // 令牌校验：若期间同一设备已开始下一笔，不误杀新会话。
        _uiDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => CommitIfNativeMissed(deviceId, token)));
    }

    /// <summary>原生收墨兜底：ContextIdle 时若该设备会话仍未被 StrokeCollected→FreezeFinalize 消费
    /// （原生提交缺失：捕获丢失/模式瞬切/手势抑制丢笔等），改走自绘提交补回干墨，避免"湿墨有、抬笔后干墨没了"；
    /// 正常提交此时会话已结束（令牌校验失败），不会重复提交。令牌校验同时防止误杀同设备新一笔。</summary>
    private void CommitIfNativeMissed(int deviceId, long token)
    {
        bool alive;
        lock (_sync)
        {
            alive = _sessions.TryGetValue(deviceId, out var session)
                    && session.Token == token && session.InProgress;
        }
        if (!alive)
            return;
        ConsoleLog.Write("时间笔锋", $"原生收墨缺失补提交 dev={deviceId}");
        CommitSelfDrawnStroke(deviceId);
    }

    /// <summary>补收笔：把"一直没收到抬笔"的会话按最后一点时刻正常收笔，避免湿墨常驻（擦不到/选不中的僵尸笔）
    /// 或整笔丢失。宿主在"所有触点已抬起"时按 Background 调用（UI 线程）。</summary>
    public void FinalizeOrphanSessions()
    {
        List<int> orphans = new();
        lock (_sync)
        {
            foreach (var pair in _sessions)
            {
                if (pair.Value.UpElapsedMs <= 0)
                    orphans.Add(pair.Key);
            }
        }
        foreach (int deviceId in orphans)
            FinalizeOrphan(deviceId);
    }

    /// <summary>单个僵死会话补收笔（UI 线程）。</summary>
    private void FinalizeOrphan(int deviceId)
    {
        int tabletDeviceId;
        int samples;
        long token;
        lock (_sync)
        {
            if (!_sessions.TryGetValue(deviceId, out var session) || session.UpElapsedMs > 0)
                return;
            double idle = session.Clock.Elapsed.TotalMilliseconds - session.LastSampleElapsedMs;
            // 刚落笔的新会话（采样极少且仍在收点）不是僵死会话：宿主"触点清零"后可能已经开始了下一笔
            if (session.Samples.Count < 3 && idle < 200)
                return;
            // 用最后一点时刻当"抬笔时刻"：避免用活时钟把末点点龄灌大 → 定格成全宽圆点
            session.UpElapsedMs = Math.Max(1.0, session.LastSampleElapsedMs);
            tabletDeviceId = session.TabletDeviceId;
            samples = session.Samples.Count;
            token = session.Token;
            // 已判定为僵死（长时间无采样）＝该设备实际早已抬起、抬笔事件丢失：撤掉主设备登记，
            // 防它占着第一支身份让后续真正书写的手/笔采集不到湿墨
            _downDevices.Remove(deviceId);
            if (_primaryDeviceId == deviceId)
                _primaryDeviceId = -1;
        }
        ConsoleLog.Write("时间笔锋", $"丢失抬笔补收笔 dev={deviceId} 采样={samples}");
        bool laser;
        lock (_sync)
            laser = _sessions.TryGetValue(deviceId, out var laserSession) && laserSession.Laser;
        if (laser)
        {
            FinalizeLaserStroke(deviceId, token);
            return;
        }
        if (ShouldCommitOnUp(deviceId, tabletDeviceId))
        {
            CommitSelfDrawnStroke(deviceId);
            return;
        }
        _overlay.RunOnRender(() => RenderSessionIfToken(deviceId, token, useUpTime: true));
        EndSession(deviceId);
    }

    /// <summary>抬笔是否由控制器自建 Stroke 入集合：多触摸模式下全部设备（画笔模式固定 EditingMode=None，
    /// 原生命中管线关闭，所有设备都由叠加层自绘）都为真；其余模式仅副设备为真（主设备由 InkCanvas 原生提交）。</summary>
    internal bool ShouldCommitOnUp(int deviceId, int tabletDeviceId)
    {
        lock (_sync)
        {
            if (_selfDrawAllDevices)
                return true;
            return deviceId != _primaryDeviceId;
        }
    }

    /// <summary>数位笔平板判定（缓存）：多触摸模式下数位笔仍走原生命中管线，触摸设备才自绘提交。</summary>
    private bool IsStylusTablet(int tabletDeviceId)
    {
        lock (_sync)
        {
            if (_stylusTablets.TryGetValue(tabletDeviceId, out bool cached))
                return cached;
        }
        bool isStylus = false;
        try
        {
            foreach (TabletDevice tablet in Tablet.TabletDevices)
            {
                if (tablet.Id != tabletDeviceId)
                    continue;
                isStylus = tablet.Type == TabletDeviceType.Stylus;
                break;
            }
        }
        catch
        {
            // 平板服务不可用时按触摸处理（宁可自绘提交，也不丢墨）
        }
        lock (_sync)
            _stylusTablets[tabletDeviceId] = isStylus;
        return isStylus;
    }

    /// <summary>用会话采样自建 Stroke（原始压力）并交给宿主：宿主 Add 到 Strokes → StrokeCollected
    /// （InkStyle 3 在其中按设备定格）→ 再回到这里清场。</summary>
    private void CommitSelfDrawnStroke(int deviceId)
    {
        Stroke? stroke = null;
        lock (_sync)
        {
            // 原地点击（按下后不移动）：抬起点与落笔点坐标/压力相同，被判重拒收，会话只有 1 个采样点。
            // 单点笔画即圆点（与原生 InkCanvas 的点击结果一致），不能按"至少 2 点"丢弃，否则多指书写/多触摸模式点按不留墨迹。
            if (_sessions.TryGetValue(deviceId, out var session) && session.Samples.Count >= 1)
            {
                var points = new StylusPointCollection(session.Samples.Count);
                foreach (var sample in session.Samples)
                    points.Add(new StylusPoint(sample.X, sample.Y, (float)sample.P));
                stroke = new Stroke(points)
                {
                    DrawingAttributes = _canvas.DefaultDrawingAttributes.Clone()
                };
                stroke.AddPropertyData(SelfDrawnDeviceGuid, deviceId);
            }
        }
        if (stroke == null)
        {
            EndSession(deviceId);
            return;
        }
        StrokeReady?.Invoke(stroke, deviceId);
        EndSession(deviceId);   // 幂等：style 3 已在 FreezeFinalize 内清过
    }

    // ───────────────────────────── 渲染线程上下文 ─────────────────────────────

    private void OnUi(Action action)
    {
        if (_uiDispatcher.CheckAccess())
        {
            try { action(); }
            catch (Exception ex) { App.Log("TimePressureRender", ex); }
            return;
        }
        _uiDispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            try { action(); }
            catch (Exception ex) { App.Log("TimePressureRender", ex); }
        }));
    }

    /// <summary>渲染帧时钟（RenderDispatcher 线程）：笔画进行中 8ms 驱动生长动画，空闲停止。</summary>
    private void EnsureFrameClock()
    {
        if (_frameTimer != null)
            return;
        _frameTimer = new DispatcherTimer(DispatcherPriority.Render, _overlay.RenderDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(8),
        };
        _frameTimer.Tick += (_, _) => RenderAllPending();
    }

    private void StartFrameClock()
    {
        EnsureFrameClock();
        _frameTimer?.Start();
    }

    private void StopFrameClock() => _frameTimer?.Stop();

    /// <summary>新采样到达时合并触发一次立即渲染（笔线程/任意线程调用）。</summary>
    private void RequestRender()
    {
        if (Volatile.Read(ref _uiSessionCount) > 0 && Interlocked.Exchange(ref _uiRenderRequested, 1) == 0)
            _uiDispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(RenderUiAllPending));
        if (Interlocked.Exchange(ref _renderRequested, 1) == 0)
            _overlay.RunOnRender(RenderAllPending);
    }

    /// <summary>渲染全部活动会话 + 10 秒僵死兜底（RenderDispatcher 线程）。</summary>
    private void RenderAllPending()
    {
        Interlocked.Exchange(ref _renderRequested, 0);
        List<int> stale = new();
        bool hasSessions;
        lock (_sync)
        {
            hasSessions = _sessions.Count > 0;
            // 兜底：抬笔事件和宿主"触点清零"信号都丢失时，空闲 ≥10s 的会话按最后一点补收笔。
            // 阈值保守，避免把正常长按不动误判成僵死。
            foreach (var pair in _sessions)
            {
                if (pair.Value.UpElapsedMs > 0)
                    continue;
                if (pair.Value.Clock.Elapsed.TotalMilliseconds - pair.Value.LastSampleElapsedMs >= 10000)
                    stale.Add(pair.Key);
            }
        }
        // 激光淡出：任一激光会话仍在绘制即视为持续活动（刷新全局时钟）；每帧统一更新所有激光层透明度
        long nowMs = Environment.TickCount64;
        foreach (var render in _renderSessions.Values)
        {
            if (render.Laser && !render.Ended)
            {
                _laserLastActivityMs = nowMs;
                break;
            }
        }
        TickLaserFade(nowMs);
        if (!hasSessions && _laserLayers.Count == 0)
        {
            StopFrameClock();
            return;
        }
        if (_renderSessions.Count == 0)
        {
            // 只有半透明（UI 线程）会话或仅剩激光淡出：不空跑渲染线程帧，僵死兜底仍执行
            if (_laserLayers.Count == 0)
                StopFrameClock();
            foreach (int id in stale)
            {
                int staleId = id;
                OnUi(() => FinalizeOrphan(staleId));
            }
            return;
        }
        foreach (int id in new List<int>(_renderSessions.Keys))
        {
            if (_renderSessions.TryGetValue(id, out var render) && render.Ended)
                continue;   // 已结束会话的末帧已定格，不再随活时钟重绘（等待隐藏/清层）
            RenderSession(id, useUpTime: false);
        }
        foreach (int id in stale)
        {
            int staleId = id;
            OnUi(() => FinalizeOrphan(staleId));
        }
        if (_renderSessions.Count == 0 && _laserLayers.Count == 0)
            StopFrameClock();
    }

    /// <summary>每帧更新全部激光笔迹的不透明度（整条淡出）：抬手 1s 后 1s 内线性 1→0，归零即移除层（渲染线程）。</summary>
    private void TickLaserFade(long nowMs)
    {
        if (_laserLayers.Count == 0)
            return;
        double elapsed = nowMs - _laserLastActivityMs;
        double opacity = elapsed <= 1000 ? 1.0 : Math.Max(0.0, 1.0 - (elapsed - 1000) / 1000.0);
        List<long>? finished = null;
        foreach (var pair in _laserLayers)
        {
            var root = pair.Value.Layer.Root;
            if (Math.Abs(root.Opacity - opacity) > 1e-4)
                root.Opacity = opacity;
            if (opacity <= 0)
                (finished ??= new List<long>()).Add(pair.Key);
        }
        if (finished == null)
            return;
        List<LaserStrokeSnapshot>? vanished = null;
        foreach (long id in finished)
        {
            _overlay.RemoveLaserLayer(id);
            if (_laserLayers.Remove(id, out var state) && !state.NoCommit && state.Snapshot != null)
                (vanished ??= new List<LaserStrokeSnapshot>()).Add(state.Snapshot);
        }
        Volatile.Write(ref _laserLayerCount, _laserLayers.Count);
        if (vanished != null)
        {
            // 消失时才入撤销栈：本次一起淡出的多笔合并为一组（回放恢复的层 NoCommit 不再重复入栈）
            var batch = vanished;
            OnUi(() => LaserStrokesVanished?.Invoke(batch));
        }
    }

    /// <summary>撤销/重做回放一组激光笔迹：show=true 重新显示（NoCommit：淡出后不再重复入撤销栈，统一重新开始 1s 等待 + 1s 淡出）；
    /// show=false 立即移除其中仍在显示的层。</summary>
    public void ReplayLaserStrokes(IReadOnlyList<LaserStrokeSnapshot> snapshots, bool show)
    {
        if (snapshots == null || snapshots.Count == 0)
            return;
        if (show)
            _overlay.SetDisplayVisible(true);   // 叠加层可能被普通湿墨收笔隐藏
        _overlay.RunOnRender(() =>
        {
            if (!show)
            {
                bool removedAny = false;
                foreach (var snap in snapshots)
                {
                    if (_laserLayers.Remove(snap.LaserId))
                    {
                        _overlay.RemoveLaserLayer(snap.LaserId);
                        removedAny = true;
                    }
                }
                if (removedAny)
                {
                    Volatile.Write(ref _laserLayerCount, _laserLayers.Count);
                    if (_renderSessions.Count == 0 && _laserLayers.Count == 0)
                        StopFrameClock();
                }
                return;
            }
            bool shownAny = false;
            foreach (var snap in snapshots)
            {
                if (snap == null || snap.Points.Count == 0)
                    continue;
                var layer = _overlay.AddLaserLayer(snap.LaserId);
                if (layer == null)
                    continue;
                var config = Volatile.Read(ref _renderConfig);
                using (var dc = _overlay.OpenGrowing(layer))
                    DrawLaserSnapshot(dc, snap, config);
                layer.Root.Opacity = 1.0;
                _laserLayers[snap.LaserId] = new LaserLayerState { LaserId = snap.LaserId, Layer = layer, Snapshot = snap, NoCommit = true };
                shownAny = true;
            }
            if (shownAny)
            {
                Volatile.Write(ref _laserLayerCount, _laserLayers.Count);
                _laserLastActivityMs = Environment.TickCount64;   // 恢复显示 = 激光活动：统一重新开始 1s 等待 + 1s 淡出
                StartFrameClock();
            }
        });
    }

    /// <summary>清除全部激光笔迹视觉层（切出激光/清屏/卸载）。</summary>
    public void ClearLaserStrokes()
    {
        _overlay.RunOnRender(() =>
        {
            _laserLayers.Clear();
            _overlay.ClearLaserLayers();
            Volatile.Write(ref _laserLayerCount, 0);
            if (_renderSessions.Count == 0)
                StopFrameClock();
        });
    }

    /// <summary>在渲染线程建立会话视觉层并立即画首帧（落笔首帧不等 UI 线程、不等帧时钟）。</summary>
    private void BeginRenderSession(int deviceId, long token, WetRenderConfig? config)
    {
        DeviceSession session;
        lock (_sync)
        {
            if (!_sessions.TryGetValue(deviceId, out var found) || found.Token != token || !found.InProgress)
                return;
            session = found;
        }
        // 只清掉非活动/旧令牌的残留层（隐藏期间未清完的旧湿墨），避免恢复可见时旧层闪现；
        // 其它仍在书写中的设备（多指自绘）必须保留视觉层：否则后落笔手指会把先落笔手指的湿墨层整个抹掉
        foreach (int id in new List<int>(_renderSessions.Keys))
        {
            if (id == deviceId && _renderSessions[id].Token == token)
                continue;
            long otherToken = _renderSessions[id].Token;
            bool otherAlive;
            lock (_sync)
            {
                otherAlive = _sessions.TryGetValue(id, out var other)
                             && other.InProgress && other.Token == otherToken;
            }
            if (otherAlive)
                continue;
            _overlay.RemoveSessionLayer(id);
            _renderSessions.Remove(id);
        }
        var layer = _overlay.AddSessionLayer(deviceId);
        if (layer == null)
            return;
        var wet = config != null ? config.WetAttributes.Clone() : new DrawingAttributes();
        wet.FitToCurve = false;
        _renderSessions[deviceId] = new RenderSessionState
        {
            DeviceId = deviceId,
            Token = token,
            Session = session,
            Layer = layer,
            CommittedBoundary = 0,
            Translucent = !session.Laser && wet.Color.A < 255,
            Laser = session.Laser,
            LaserId = session.LaserId,
            WetAttributes = wet,
            WetSource = config?.WetAttributes,
        };
        if (session.Laser)
            _laserLastActivityMs = Environment.TickCount64;   // 新落笔 = 激光活动：旧笔瞬间恢复不透明度并重新计时
        StartFrameClock();
        RenderSession(deviceId, useUpTime: false);
        if (_renderSessions.ContainsKey(deviceId))
        {
            // 等渲染线程 MediaContext 把新首帧真正提交到 HostVisual 表面后，再让 UI 线程恢复可见
            // （否则恢复可见那一帧可能显示上一次隐藏前的旧表面内容/空帧）
            InkRenderThread.WaitForRenderComplete(_overlay.RenderDispatcher, () =>
            {
                OnUi(() =>
                {
                    if (IsSessionAlive(deviceId, token))
                        _overlay.SetDisplayVisible(true);
                });
            });
        }
    }

    /// <summary>该设备会话是否仍是同一令牌且进行中（UI 线程恢复可见前校验）。</summary>
    private bool IsSessionAlive(int deviceId, long token)
    {
        lock (_sync)
            return _sessions.TryGetValue(deviceId, out var session) && session.Token == token && session.InProgress;
    }

    /// <summary>按令牌渲染末帧（会话已结束/被替换则跳过；RenderDispatcher 线程）。</summary>
    private void RenderSessionIfToken(int deviceId, long token, bool useUpTime)
    {
        if (!_renderSessions.TryGetValue(deviceId, out var render) || render.Token != token)
            return;
        RenderSession(deviceId, useUpTime);
    }

    /// <summary>移除渲染层（按令牌校验：旧清场不得误删同设备新一笔的层；RenderDispatcher 线程）。</summary>
    private void EndRenderSession(int deviceId, long token)
    {
        if (!_renderSessions.TryGetValue(deviceId, out var render) || render.Token != token)
            return;
        _renderSessions.Remove(deviceId);
        _overlay.RemoveSessionLayer(deviceId);
        if (_renderSessions.Count == 0 && _laserLayers.Count == 0)
            StopFrameClock();
    }

    // ───────────────────────────── UI 线程半透明湿墨渲染（荧光笔） ─────────────────────────────

    /// <summary>UI 线程渲染帧时钟：半透明会话活动时 8ms 驱动生长动画，空闲停止。</summary>
    private void EnsureUiFrameClock()
    {
        if (_uiFrameTimer != null)
            return;
        _uiFrameTimer = new DispatcherTimer(DispatcherPriority.Render, _uiDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(8),
        };
        _uiFrameTimer.Tick += (_, _) => RenderUiAllPending();
    }

    private void StartUiFrameClock()
    {
        EnsureUiFrameClock();
        _uiFrameTimer?.Start();
    }

    private void StopUiFrameClock() => _uiFrameTimer?.Stop();

    /// <summary>在 UI 线程建立半透明湿墨层并画首帧（与干墨同一 UI MediaContext）。</summary>
    private void BeginUiRenderSession(int deviceId, long token, WetRenderConfig? config)
    {
        DeviceSession session;
        lock (_sync)
        {
            if (!_sessions.TryGetValue(deviceId, out var found) || found.Token != token || !found.InProgress)
                return;
            session = found;
        }
        // 清掉非活动/旧令牌的残留 UI 层（其他仍在写的设备保留）
        foreach (int id in new List<int>(_uiSessions.Keys))
        {
            if (id == deviceId && _uiSessions[id].Token == token)
                continue;
            long otherToken = _uiSessions[id].Token;
            bool otherAlive;
            lock (_sync)
            {
                otherAlive = _sessions.TryGetValue(id, out var other)
                             && other.InProgress && other.Token == otherToken;
            }
            if (otherAlive)
                continue;
            _uiSessions.Remove(id);
            _overlay.RemoveUiSessionLayer(id);
        }
        var layer = _overlay.AddUiSessionLayer(deviceId);
        if (layer == null)
            return;
        var wet = config != null ? config.WetAttributes.Clone() : new DrawingAttributes();
        wet.FitToCurve = false;
        _uiSessions[deviceId] = new UiRenderSession
        {
            DeviceId = deviceId,
            Token = token,
            Session = session,
            Layer = layer,
            WetAttributes = wet,
            WetSource = config?.WetAttributes,
        };
        _uiSessionCount = _uiSessions.Count;
        StartUiFrameClock();
        RenderUiSession(deviceId, useUpTime: false);
    }

    /// <summary>渲染单个半透明会话（UI 线程）：整段生长层每帧重绘（荧光笔不提交 committed，避免 alpha 接缝叠加）。</summary>
    private void RenderUiSession(int deviceId, bool useUpTime)
    {
        if (!_uiSessions.TryGetValue(deviceId, out var render))
            return;
        var config = Volatile.Read(ref _renderConfig);
        if (config != null && !ReferenceEquals(render.WetSource, config.WetAttributes))
        {
            var wet = config.WetAttributes.Clone();
            wet.FitToCurve = false;
            render.WetAttributes = wet;
            render.WetSource = config.WetAttributes;
        }
        double growMs = config?.GrowMs ?? GrowMs;
        List<TimePressureSample> snapshot;
        double now;
        lock (_sync)
        {
            var session = render.Session;
            if (session.Samples.Count == 0)
                return;
            snapshot = session.Samples.GetRange(0, session.Samples.Count);
            now = useUpTime && session.UpElapsedMs > 0 ? session.UpElapsedMs : session.Clock.Elapsed.TotalMilliseconds;
        }
        int count = snapshot.Count;
        if (count < 2)
            return;
        using var dc = render.Layer.Growing.RenderOpen();
        DrawStroke(dc, snapshot, 0, count - 1, now, capOnly: false, growMs, config, render.WetAttributes);
    }

    /// <summary>渲染全部半透明会话 + 10 秒僵死兜底（UI 线程）。</summary>
    private void RenderUiAllPending()
    {
        Interlocked.Exchange(ref _uiRenderRequested, 0);
        List<int> stale = new();
        lock (_sync)
        {
            foreach (var pair in _sessions)
            {
                if (pair.Value.UpElapsedMs > 0)
                    continue;
                if (pair.Value.Clock.Elapsed.TotalMilliseconds - pair.Value.LastSampleElapsedMs >= 10000)
                    stale.Add(pair.Key);
            }
        }
        foreach (int id in new List<int>(_uiSessions.Keys))
            RenderUiSession(id, useUpTime: false);
        foreach (int id in stale)
            FinalizeOrphan(id);
        if (_uiSessions.Count == 0)
            StopUiFrameClock();
    }

    /// <summary>UI 线程移除半透明湿墨层（与干墨加入同一 UI 调用栈 → 同帧原子切换：不重叠不发亮、不空白）。</summary>
    private void EndUiSession(int deviceId, long token)
    {
        if (!_uiSessions.TryGetValue(deviceId, out var render) || render.Token != token)
            return;
        _uiSessions.Remove(deviceId);
        _overlay.RemoveUiSessionLayer(deviceId);
        _uiSessionCount = _uiSessions.Count;
        if (_uiSessions.Count == 0)
            StopUiFrameClock();
    }

    /// <summary>渲染单设备会话（RenderDispatcher 线程）：抬笔后（useUpTime）以抬笔时刻计算点龄，使湿墨终态与随后的干墨完全一致。</summary>
    private void RenderSession(int deviceId, bool useUpTime)
    {
        if (!_renderSessions.TryGetValue(deviceId, out var render))
            return;
        var config = Volatile.Read(ref _renderConfig);
        bool laser = render.Laser;
        if (config != null)
        {
            if (!laser)
                render.Translucent = config.WetAttributes.Color.A < 255;
            if (!ReferenceEquals(render.WetSource, config.WetAttributes))
            {
                var wet = config.WetAttributes.Clone();
                wet.FitToCurve = false;
                render.WetAttributes = wet;
                render.WetSource = config.WetAttributes;
            }
        }
        double growMs = config?.GrowMs ?? GrowMs;
        List<TimePressureSample> snapshot;
        int snapFrom;
        int localBoundary;
        double now;
        lock (_sync)
        {
            // 用渲染会话持有的会话引用：EndSession 移除 _sessions 后仍能按抬笔时刻渲染末帧（定格）
            var session = render.Session;
            if (session.Samples.Count == 0)
                return;
            // 有限窗口快照：只取「已提交边界 - 重叠点」之后的未提交段——已提交段永不重算，
            // 锁内拷贝与随后的成熟扫描均为 O(窗口)（≈ CommitBatchPoints + 当帧新增），
            // 不再随整笔采样变长（持锁时间短 → 笔线程 AppendSamples 不再被渲染线程长时间阻塞）。
            snapFrom = Math.Max(0, render.CommittedBoundary - CommitOverlap);
            snapshot = session.Samples.GetRange(snapFrom, session.Samples.Count - snapFrom);
            localBoundary = render.CommittedBoundary - snapFrom;
            // 定格/末帧以抬笔包时刻为基准（排除渲染处理延迟）；书写中用活时钟
            now = useUpTime && session.UpElapsedMs > 0 ? session.UpElapsedMs : session.Clock.Elapsed.TotalMilliseconds;
        }

        int count = snapshot.Count;
        if (count == 0)
            return;

        // 1) 已长满段（点龄 ≥ GrowMs）：窗口内局部下标从已提交边界起扫描（窗口之前的点必然已成熟/已提交）。
        // 攒够 CommitBatchPoints 才追加一个 committed 视觉——冻结式提交不变（已提交段永不重算），
        // 但长笔画的 DrawingVisual 数量从 ≈ 帧数 降为 ≈ 总点数/64。
        // 未提交的成熟点继续画在生长层：age ≥ GrowMs 时公式结果恒等于 cap，与提交后完全一致——攒批无视觉差异。
        int localMature = localBoundary;
        while (localMature < count && (now - snapshot[localMature].T) >= growMs)
            localMature++;
        int pending = localMature - localBoundary;   // 已成熟未提交的点数
        // 半透明笔永不提交：已定型段/生长段在接缝处会重复绘制同一个圆头端点，
        // 荧光笔 alpha 叠加后就是周期性深色圆点。整笔只留生长层，单一连续路径每帧重绘。
        bool flush = !render.Translucent && !laser && (useUpTime ? pending >= 1 : pending >= CommitBatchPoints);
        int growingFrom;
        if (flush)
        {
            // 快照起点即「旧边界 - 重叠点」→ 提交段在窗口内恒为 [0, localMature-1]（含重叠点衔接）。
            var visual = _overlay.AddCommittedVisual(render.Layer);
            using (var dc = visual.RenderOpen())
                DrawStroke(dc, snapshot, 0, localMature - 1, now, capOnly: true, growMs, config, render.WetAttributes);
            render.CommittedBoundary = snapFrom + localMature;
            growingFrom = Math.Max(0, localMature - CommitOverlap);
        }
        else
        {
            growingFrom = Math.Max(0, localBoundary - CommitOverlap);
        }

        // 2) 生长段（重叠点起到窗口末尾）：每帧按各点龄重算压力重绘
        if (laser)
        {
            // 激光笔：整笔重绘（含笔色阴影），不攒批避免半透明阴影在接缝处叠加；恒定宽度无笔锋
            using var dc = _overlay.OpenGrowing(render.Layer);
            DrawLaserSamples(dc, snapshot, config, render.WetAttributes);
        }
        else if (count - 1 - growingFrom >= 1)
        {
            using var dc = _overlay.OpenGrowing(render.Layer);
            DrawStroke(dc, snapshot, growingFrom, count - 1, now, capOnly: false, growMs, config, render.WetAttributes);
        }
    }

    /// <summary>绘制激光笔迹采样（整条，含阴影与主笔迹；RenderDispatcher 线程）。</summary>
    private void DrawLaserSamples(DrawingContext dc, List<TimePressureSample> snapshot, WetRenderConfig? config, DrawingAttributes? wet)
    {
        if (wet == null || snapshot.Count == 0)
            return;
        var points = new StylusPointCollection(snapshot.Count);
        for (int i = 0; i < snapshot.Count; i++)
        {
            var s = snapshot[i];
            points.Add(new StylusPoint(s.X, s.Y, 0.5f));
        }
        DrawLaserPath(dc, points, wet, config);
    }

    /// <summary>重做重显：按快照绘制整条激光笔迹（RenderDispatcher 线程）。</summary>
    private void DrawLaserSnapshot(DrawingContext dc, LaserStrokeSnapshot snapshot, WetRenderConfig? config)
    {
        var wet = new DrawingAttributes
        {
            Color = snapshot.Color,
            Width = snapshot.Width,
            Height = snapshot.Width,
            IsHighlighter = false,
            IgnorePressure = true,
            StylusTip = StylusTip.Ellipse,
            StylusTipTransform = Matrix.Identity,
            FitToCurve = false,
        };
        DrawLaserPath(dc, snapshot.Points, wet, config);
    }

    /// <summary>激光笔迹路径绘制：先画居中光晕（同笔色半透明、宽度随主笔迹粗细放大），再画选中色主笔迹（不透明），
    /// 最后居中叠加白色内芯（宽 = 主笔宽×0.5）→ 整条墨迹边缘为选中色、中间为白色。
    /// 单点（点击）画圆点；恒定宽度、圆头圆角、无笔锋。</summary>
    private void DrawLaserPath(DrawingContext dc, StylusPointCollection points, DrawingAttributes wet, WetRenderConfig? config)
    {
        if (points.Count == 0)
            return;
        var color = wet.Color;
        var mainDa = wet.Clone();
        mainDa.Color = Color.FromArgb(255, color.R, color.G, color.B);
        mainDa.IsHighlighter = false;
        mainDa.IgnorePressure = true;
        mainDa.StylusTip = StylusTip.Ellipse;
        mainDa.StylusTipTransform = Matrix.Identity;
        mainDa.FitToCurve = false;

        double scale = Math.Max(0.01, config?.DisplayScale ?? DisplayScale);
        // 光晕：同笔色半透明，屏幕宽度 = 主笔宽×1.8 + 2（随粗细等比变大），居中画在主笔迹下方
        var glowDa = mainDa.Clone();
        glowDa.Color = Color.FromArgb(85, color.R, color.G, color.B);
        double glowWidth = mainDa.Width * 1.8 + 2.0 / scale;
        glowDa.Width = glowWidth;
        glowDa.Height = glowWidth;

        // 中间白色内芯：宽 = 主笔宽×0.5 居中叠加 → 每侧边缘保留 25% 选中色
        var coreDa = mainDa.Clone();
        coreDa.Color = Color.FromArgb(255, 255, 255, 255);
        coreDa.Width = mainDa.Width * 0.5;
        coreDa.Height = mainDa.Width * 0.5;

        if (points.Count == 1)
        {
            var p = points[0];
            double gr = Math.Max(0.5, glowWidth / 2.0);
            double r = Math.Max(0.5, mainDa.Width / 2.0);
            var glowBrush = new SolidColorBrush(glowDa.Color);
            var mainBrush = new SolidColorBrush(mainDa.Color);
            var coreBrush = new SolidColorBrush(coreDa.Color);
            glowBrush.Freeze();
            mainBrush.Freeze();
            coreBrush.Freeze();
            dc.DrawEllipse(glowBrush, null, new Point(p.X, p.Y), gr, gr);
            dc.DrawEllipse(mainBrush, null, new Point(p.X, p.Y), r, r);
            dc.DrawEllipse(coreBrush, null, new Point(p.X, p.Y), r * 0.5, r * 0.5);
            return;
        }

        new Stroke(points, glowDa).Draw(dc);
        new Stroke(points, mainDa).Draw(dc);
        new Stroke(points, coreDa).Draw(dc);
    }

    /// <summary>激光抬笔定格（RenderDispatcher 线程）：末帧定格后把设备会话层迁入激光淡出列表，不提交干墨；
    /// 生成快照交 UI 线程触发 LaserStrokeReady（宿主入撤销栈）。</summary>
    private void FinalizeLaserStroke(int deviceId, long token)
    {
        _overlay.RunOnRender(() =>
        {
            if (!_renderSessions.TryGetValue(deviceId, out var render) || render.Token != token)
            {
                OnUi(() => EndSession(deviceId));
                return;
            }
            render.Ended = true;
            RenderSession(deviceId, useUpTime: true);
            long laserId = render.LaserId;
            var wet = render.WetAttributes;
            LaserStrokeSnapshot? snapshot = null;
            if (wet != null)
            {
                var pts = new StylusPointCollection();
                lock (_sync)
                {
                    foreach (var s in render.Session.Samples)
                        pts.Add(new StylusPoint(s.X, s.Y, 0.5f));
                }
                snapshot = new LaserStrokeSnapshot
                {
                    LaserId = laserId,
                    Points = pts,
                    Color = wet.Color,
                    Width = wet.Width,
                };
            }
            var moved = _overlay.MoveSessionLayerToLaser(deviceId, laserId);
            if (moved != null)
            {
                moved.Root.Opacity = 1.0;
                _laserLayers[laserId] = new LaserLayerState { LaserId = laserId, Layer = moved, Snapshot = snapshot };
            }
            _renderSessions.Remove(deviceId);
            Volatile.Write(ref _laserLayerCount, _laserLayers.Count);
            _laserLastActivityMs = Environment.TickCount64;
            StartFrameClock();
            OnUi(() => EndSession(deviceId));
        });
    }

    /// <summary>绘制一段湿墨（RenderDispatcher 线程，只读配置快照与会话 DA，不访问画布对象）。</summary>
    private void DrawStroke(DrawingContext dc, List<TimePressureSample> snapshot, int from, int to,
        double now, bool capOnly, double growMs, WetRenderConfig? config, DrawingAttributes? wet)
    {
        if (to - from < 1)
            return;
        // 非时间笔锋（屏蔽模式/副设备自绘）：湿墨从落笔起即等宽封顶，无生长动画（生长是时间笔锋专属）
        bool instant = !_collectArmed;
        double tip = TipPressure(config);
        var points = new StylusPointCollection(to - from + 1);
        for (int i = from; i <= to; i++)
        {
            var sample = snapshot[i];
            double cap = CapPressure(sample, config, tip);
            double pressure = capOnly || instant
                ? cap
                : tip + (cap - tip) * Math.Min(1.0, Math.Max(0.0, (now - sample.T) / Math.Max(1.0, growMs)));
            points.Add(new StylusPoint(sample.X, sample.Y, (float)pressure));
        }
        new Stroke(points, wet ?? new DrawingAttributes()).Draw(dc);
    }

    // ───────────────────────────── 抬笔定格 ─────────────────────────────

    /// <summary>主设备重载：取主设备会话；画板多触摸模式下原生收墨的是数位笔（可能是副会话），
    /// 先按"数位笔平板 + 最近抬笔"选；都不匹配时退回主设备/唯一会话，仍无则不改写、保持原样。</summary>
    public void FreezeFinalize(Stroke stroke, bool pressureEnabled)
    {
        int deviceId = -1;
        lock (_sync)
        {
            if (_selfDrawAllDevices)
            {
                double latestUp = -1;
                foreach (var pair in _sessions)
                {
                    if (!_stylusTablets.TryGetValue(pair.Value.TabletDeviceId, out bool isStylus) || !isStylus)
                        continue;   // 触摸设备的笔画由叠加层自绘提交，不走这里
                    if (pair.Value.UpElapsedMs > latestUp)
                    {
                        latestUp = pair.Value.UpElapsedMs;
                        deviceId = pair.Key;
                    }
                }
            }
            if (deviceId == -1 && _primaryDeviceId != -1 && _sessions.ContainsKey(_primaryDeviceId))
            {
                deviceId = _primaryDeviceId;
            }
            else if (deviceId == -1 && _sessions.Count == 1)
            {
                foreach (int id in _sessions.Keys)
                    deviceId = id;
            }
            else if (deviceId == -1 && _sessions.Count > 1)
            {
                double latestUp = -1;
                foreach (var pair in _sessions)
                {
                    if (pair.Value.UpElapsedMs > latestUp)
                    {
                        latestUp = pair.Value.UpElapsedMs;
                        deviceId = pair.Key;
                    }
                }
            }
        }
        if (deviceId == -1)
            return;
        FreezeFinalize(deviceId, stroke, pressureEnabled);
    }

    /// <summary>抬笔定格：把每个墨迹点的最终压力写回 Stroke（供 StrokeCollected 的 case 3 调用）。
    /// 点龄 = 抬笔时刻 − 该点诞生时刻；点数与采样数不一致时按首尾时间线性插值映射，采样缺失时保持原样。</summary>
    public void FreezeFinalize(int deviceId, Stroke stroke, bool pressureEnabled)
    {
        List<TimePressureSample>? snapshot = null;
        double now = 0;
        double growMs = GrowMs;
        Stopwatch? clock = null;
        lock (_sync)
        {
            if (_sessions.TryGetValue(deviceId, out var session))
            {
                snapshot = new List<TimePressureSample>(session.Samples);
                // 以抬笔时刻为"现在"：StrokeCollected 在此先于冒泡 StylusUp 触发，此时可能还没有抬笔记录，
                // 退回"最后一次采样时刻"（最接近真实抬笔）；绝不能用活时钟——会把末点点龄灌大，
                // 快速甩笔会被定格成全宽圆点。
                now = session.UpElapsedMs > 0
                    ? session.UpElapsedMs
                    : session.LastSampleElapsedMs;
                clock = session.Clock;   // 单点补长动画用：EndSession 只移除会话，Stopwatch 仍在走
            }
        }

        var stylusPoints = stroke.StylusPoints;
        int count = stylusPoints.Count;
        // 未采到任何样本（例如武装状态晚于落笔生效）：不改写压力，保持原样，避免把整条笔画压成针尖细线
        if (snapshot is { Count: > 0 } && count > 0)
        {
            double tip = TipPressure(Volatile.Read(ref _renderConfig));
            bool haveSamples = snapshot.Count >= 2;
            double span = haveSamples ? Math.Max(1e-6, snapshot[^1].T - snapshot[0].T) : 1e-6;
            double t0 = haveSamples ? snapshot[0].T : 0.0;

            var rebuilt = new StylusPointCollection();
            var growth = new List<(double Birth, double Cap, int Index)>();   // 过短墨迹补长用：各点出生时刻与终压
            for (int i = 0; i < count; i++)
            {
                double birth;
                double hardware;
                if (snapshot.Count == count)
                {
                    birth = snapshot[i].T;
                    hardware = snapshot[i].P;
                }
                else if (haveSamples)
                {
                    double ratio = count == 1 ? 0.0 : (double)i / (count - 1);
                    birth = t0 + span * ratio;
                    hardware = snapshot[(int)Math.Round(ratio * (snapshot.Count - 1))].P;
                }
                else
                {
                    birth = 0.0;
                    hardware = 0.5;
                }

                double cap = pressureEnabled ? hardware : 0.5;
                if (double.IsNaN(cap) || cap <= 0)
                    cap = 0.5;
                cap = Math.Max(cap, tip);

                double age = now - birth;
                double pressure = tip + (cap - tip) * Math.Min(1.0, Math.Max(0.0, age / Math.Max(1.0, growMs)));
                growth.Add((birth, cap, i));
                rebuilt.Add(new StylusPoint(stylusPoints[i].X, stylusPoints[i].Y, (float)pressure));
            }
            stroke.StylusPoints = rebuilt;

            // 墨迹过短：抬笔后不定格，逐帧生长至终宽（长度阈值按屏幕 px 换算到页面坐标，口径同 TipPressure）
            double thresholdPage = ShortInkLengthPx / Math.Max(0.01, DisplayScale);
            if (clock is not null && ShortInkLengthPx > 0 && StrokeLength(stylusPoints) < thresholdPage)
            {
                double lastBirth = growth.Count > 0 ? growth[^1].Birth : now;
                if (GrowMs - (now - lastBirth) > 1.0)
                    StartShortStrokeGrowth(stroke, growth, tip, clock, growMs);
            }
        }

        EndSession(deviceId);
    }

    /// <summary>折线总长度（页面坐标）：相邻 StylusPoint 距离累加。</summary>
    private static double StrokeLength(StylusPointCollection points)
    {
        double total = 0;
        for (int i = 1; i < points.Count; i++)
        {
            double dx = points[i].X - points[i - 1].X;
            double dy = points[i].Y - points[i - 1].Y;
            total += Math.Sqrt(dx * dx + dy * dy);
        }
        return total;
    }

    /// <summary>过短墨迹补长：抬笔时末点点龄未满 GrowMs，不停格在细线/针尖，
    /// 用短生命周期 DispatcherTimer 逐帧按各点出生时刻重算压力，直到所有点长满 GrowMs。
    /// 只改压力不改坐标：不触发 StrokeCollected、不写撤销历史；笔画若已被擦除/撤销，
    /// 改写一个不在集合中的 Stroke 无可见效果，无需成员校验。</summary>
    private void StartShortStrokeGrowth(Stroke stroke, List<(double Birth, double Cap, int Index)> growth,
        double tip, Stopwatch clock, double growMs)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Render, _uiDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        timer.Tick += (_, _) =>
        {
            double nowMs = clock.Elapsed.TotalMilliseconds;
            var points = new StylusPointCollection(growth.Count);
            bool allGrown = true;
            foreach (var (birth, cap, index) in growth)
            {
                double age = nowMs - birth;
                if (age < growMs)
                    allGrown = false;
                double pressure = tip + (cap - tip) * Math.Min(1.0, Math.Max(0.0, age / Math.Max(1.0, growMs)));
                var src = stroke.StylusPoints[index];
                points.Add(new StylusPoint(src.X, src.Y, (float)pressure));
            }
            stroke.StylusPoints = points;
            if (allGrown)
            {
                timer.Stop();
                timer = null!;
            }
        };
        timer.Start();
    }

    private void EndSession(int deviceId)
    {
        bool removed;
        bool translucent = false;
        bool laser = false;
        long token = -1;
        lock (_sync)
        {
            if (_sessions.Remove(deviceId, out var session))
            {
                removed = true;
                token = session.Token;
                translucent = session.Translucent;
                laser = session.Laser;
                session.InProgress = false;
            }
            else
                removed = false;
            if (_primaryDeviceId == deviceId)
                _primaryDeviceId = -1;
        }
        if (!removed)
            return;
        if (translucent)
        {
            // 半透明笔（荧光笔）：湿墨在 UI 线程渲染层，与干墨同一 UI MediaContext；
            // 同一 UI 调用栈移除湿墨层（干墨已加入），同帧原子切换：不重叠不发亮、不空白。
            OnUi(() => EndUiSession(deviceId, token));
        }
        else if (laser)
        {
            // 激光笔：不隐藏整体叠加层（其他激光层还在淡出）；未迁移的在绘层直接丢弃（中断/手势停墨）
            _overlay.RunOnRender(() => EndRenderSession(deviceId, token));
        }
        else
        {
            RequestHideWhenRendered(deviceId, token);
        }
        OnUi(() => SessionEnded?.Invoke(deviceId));   // 宿主据此移除同设备残留的预览视觉（僵尸笔兜底）
    }

    /// <summary>干墨交接：先画湿墨末帧并等渲染线程提交、再等 UI 干墨渲染上屏，最后隐藏并清层（无活动会话时隐藏整体）。</summary>
    private void RequestHideWhenRendered(int deviceId, long token)
    {
        _overlay.RunOnRender(() =>
        {
            if (_renderSessions.TryGetValue(deviceId, out var ended) && ended.Token == token)
                ended.Ended = true;   // 先停活时钟重绘，防止定时器帧用更大点龄覆盖定格末帧
            RenderSessionIfToken(deviceId, token, useUpTime: true);   // 末帧按抬笔时刻定格，先画出来
            InkRenderThread.WaitForRenderComplete(_overlay.RenderDispatcher, () =>
            {
                // 湿墨末帧已提交；回退模式（渲染线程=UI）此时只需等 UI 渲染一次，渲染线程模式再等 UI 主窗口干墨上屏
                bool uiIsRender = ReferenceEquals(_overlay.RenderDispatcher, _uiDispatcher);
                Action finish = () => FinishHide(deviceId, token);
                if (uiIsRender)
                    InkRenderThread.WaitForRenderComplete(_uiDispatcher, finish);
                else
                    InkRenderThread.WaitForRenderComplete(_uiDispatcher, () => InkRenderThread.WaitForRenderComplete(_uiDispatcher, finish));
            });
        });
    }

    /// <summary>隐藏并清层（UI 线程，干墨已上屏后）：无活动会话才隐藏整体；清层按令牌校验，不误删同设备新一笔。</summary>
    private void FinishHide(int deviceId, long token)
    {
        bool idle;
        lock (_sync)
            idle = _sessions.Count == 0;
        if (idle && Volatile.Read(ref _laserLayerCount) == 0)
            _overlay.SetDisplayVisible(false);   // 干墨已上屏，隐藏湿墨（关闭平滑时重叠期几何一致，无可见差异）
        _overlay.RunOnRender(() => EndRenderSession(deviceId, token));   // 隐藏后清层
    }

    // ───────────────────────────── 压力换算 ─────────────────────────────

    /// <summary>起始针尖压力：把「0.1 屏幕 DIP」换算成页面坐标宽度，再折算为压力系数（读配置快照，渲染线程安全）。</summary>
    private static double TipPressure(WetRenderConfig? config)
    {
        double pageWidth = Math.Max(0.01, config?.WetWidth ?? 1.0);
        double scale = Math.Max(0.01, config?.DisplayScale ?? 1.0);
        double tipPageWidth = TipWidthPx / scale;
        return 0.5 * tipPageWidth / pageWidth;
    }

    /// <summary>封顶压力 = 该点硬件压力（压感关闭、或荧光笔且压力感应开关关时统一 0.5），且不低于起始针尖。</summary>
    private static double CapPressure(TimePressureSample sample, WetRenderConfig? config, double tip)
    {
        // 荧光笔默认无笔锋：粗细恒定不吃硬件压力（与 IgnorePressure 一致）；开关开启时与软笔同权吃压
        bool isHighlighter = config?.IsHighlighter ?? false;
        bool highlighterPressure = config?.HighlighterPressureEnabled ?? false;
        bool pressureEnabled = config?.PressureEnabled ?? true;
        double cap = (isHighlighter && !highlighterPressure) || !pressureEnabled
            ? 0.5 : sample.P;
        if (double.IsNaN(cap) || cap <= 0)
            cap = 0.5;
        return Math.Max(cap, tip);
    }
}
