using System.Collections.Generic;
using System.Windows.Input;
using System.Windows.Input.StylusPlugIns;

namespace InkCanvasForPDF.Services;

/// <summary>在绘笔画点采集（笔线程）：始终记录"第一支未抬起输入"的原始点，
/// 供双指停墨时重建被 WPF 丢弃的湿墨。与 InkCanvas 原生收墨同源（RawStylusInput），
/// 触摸提升为 Stylus 时同样可见；UI 路由事件可能被内建处理吞掉，这里不会。
/// 每支输入只采首个设备，抬笔即清空；UI 线程取点需持锁。</summary>
public sealed class InkTraceStore
{
    private readonly object _sync = new();
    private readonly List<StylusPoint> _points = new();
    private readonly HashSet<(double X, double Y, float P)> _received = new();   // 已接受的点（判重：帧内历史回放点会重复）
    private int _deviceId = -1;
    private int _tabletDeviceId = -1;

    /// <summary>当前是否有在绘输入（点集非空）。</summary>
    public bool HasPending
    {
        get { lock (_sync) return _deviceId != -1 && _points.Count > 0; }
    }

    /// <summary>当前在绘输入的 stylus 设备 id（-1 = 无；临时多指书写接管会话用）。</summary>
    public int ActiveDeviceId
    {
        get { lock (_sync) return _deviceId; }
    }

    /// <summary>当前在绘输入的平板设备 id（-1 = 无；临时多指书写接管会话用）。</summary>
    public int ActiveTabletDeviceId
    {
        get { lock (_sync) return _tabletDeviceId; }
    }

    /// <summary>取走当前在绘点集（取走即清空）。无在绘输入返回 false。</summary>
    public bool TryTake(out IReadOnlyList<StylusPoint> points)
    {
        lock (_sync)
        {
            bool had = _deviceId != -1 && _points.Count > 0;
            points = _points.ToArray();
            _points.Clear();
            _received.Clear();
            _deviceId = -1;
            _tabletDeviceId = -1;
            return had;
        }
    }

    internal void Begin(int deviceId, int tabletDeviceId, StylusPointCollection? pts)
    {
        lock (_sync)
        {
            if (_deviceId != -1)
                return;   // 已有在绘输入（第二指及后续不采）
            _deviceId = deviceId;
            _tabletDeviceId = tabletDeviceId;
            _points.Clear();
            _received.Clear();
            AddBatch(pts);
        }
    }

    internal void Append(int deviceId, StylusPointCollection? pts)
    {
        lock (_sync)
        {
            if (_deviceId == -1 || deviceId != _deviceId)
                return;
            AddBatch(pts);
        }
    }

    /// <summary>清掉不在 activeIds 中的残留在绘设备（抬笔丢失时 _deviceId 残留会让后续落笔不再记录）。</summary>
    public void DropStale(IReadOnlyCollection<int> activeIds)
    {
        lock (_sync)
        {
            if (_deviceId == -1 || activeIds.Contains(_deviceId))
                return;
            _points.Clear();
            _received.Clear();
            _deviceId = -1;
            _tabletDeviceId = -1;
        }
    }

    internal void End(int deviceId)
    {
        lock (_sync)
        {
            if (deviceId != _deviceId)
                return;
            _points.Clear();
            _received.Clear();
            _deviceId = -1;
            _tabletDeviceId = -1;
        }
    }

    /// <summary>批内逆序检测 + 逐点判重（同 TimePressureInk.AppendSamples）：
    /// 触摸提升的批可能"最新在前"，直接追加会让折线往回走；帧内历史回放点重复追加会折返——两者都是重建笔画的"刺"。</summary>
    private void AddBatch(StylusPointCollection? pts)
    {
        if (pts == null || pts.Count == 0)
            return;
        bool reverse = false;
        if (_points.Count > 0 && pts.Count >= 2)
        {
            var tail = _points[^1];
            reverse = Dist(pts[0], tail) > Dist(pts[pts.Count - 1], tail);
        }
        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[reverse ? pts.Count - 1 - i : i];
            if (!_received.Add((p.X, p.Y, p.PressureFactor)))
                continue;
            _points.Add(p);
        }
    }

    private static double Dist(StylusPoint a, StylusPoint b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return System.Math.Sqrt(dx * dx + dy * dy);
    }
}

/// <summary>把笔线程原始包转发给 <see cref="InkTraceStore"/>（无 UI 依赖）。</summary>
internal sealed class InkTracePlugIn : StylusPlugIn
{
    private readonly InkTraceStore _store;

    public InkTracePlugIn(InkTraceStore store) => _store = store;

    protected override void OnStylusDown(RawStylusInput rawStylusInput)
        => _store.Begin(rawStylusInput.StylusDeviceId, rawStylusInput.TabletDeviceId, rawStylusInput.GetStylusPoints());

    protected override void OnStylusMove(RawStylusInput rawStylusInput)
        => _store.Append(rawStylusInput.StylusDeviceId, rawStylusInput.GetStylusPoints());

    protected override void OnStylusUp(RawStylusInput rawStylusInput)
        => _store.End(rawStylusInput.StylusDeviceId);
}
