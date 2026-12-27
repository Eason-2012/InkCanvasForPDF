using System.Windows;
using System.Windows.Controls;
using InkCanvasForPDF.Services;

namespace InkCanvasForPDF.Controls;

/// <summary>PDF 页面画布：装配时间笔锋。
/// InkCanvas.DynamicRenderer 是 protected 属性，只能在子类构造函数内替换（替换会自动把自定义 DR 挂到内部 InkPresenter）。
/// 采样由 StylusPlugIn（笔线程原始包）完成，AppendSamples 内逐点拒绝帧内历史回放点。</summary>
public class PageInkCanvas : InkCanvas
{
    private readonly TimePressureDynamicRenderer _renderer;

    public PageInkCanvas()
    {
        Controller = new TimePressureController(this);
        _renderer = new TimePressureDynamicRenderer(Controller);
        DynamicRenderer = _renderer;   // InkCanvas 负责移除旧 DR、把新 DR 追加到 StylusPlugIns 末尾并挂接 RootVisual
        StylusPlugIns.Add(new TimePressurePlugIn(Controller));
        StylusPlugIns.Add(new InkTracePlugIn(TraceStore));   // 在绘点采集（双指停墨重建用，笔线程）
        // 丢失笔捕获 = 抬笔事件可能没送达：只清"没有抬笔记录"的僵死会话（正常抬笔已记录时刻，不受影响）
        LostStylusCapture += (_, e) =>
        {
            if (e.StylusDevice is { } device)
                Controller.AbortStrokeIfPending(device.Id);
        };
    }

    /// <summary>DefaultDrawingAttributes 绑定/赋值变化后补同步湿墨配置（绑定晚于 VM 通知更新时兜底，保证湿墨颜色跟随新 DA）。</summary>
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == DefaultDrawingAttributesProperty && Controller is not null)
            Controller.SyncWetAttributes();
    }

    /// <summary>本页的时间笔锋控制器（由 MainWindow 在加载/卸载与选项变化时驱动）。</summary>
    public TimePressureController Controller { get; }

    /// <summary>在绘笔画点采集（双指停墨时重建被 WPF 丢弃的湿墨）。</summary>
    public InkTraceStore TraceStore { get; } = new();
}