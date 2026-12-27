using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace InkCanvasForPDF.Controls;

/// <summary>主题色取色器的无边框浮窗：覆盖虚拟屏幕的透明命中窗口，面板放在内部 Canvas 上。
/// 点面板外由窗口背景接住（关闭且不穿透到下方控件）；失焦或 Esc 关闭；全屏吸管期间临时忽略失焦关闭。</summary>
public sealed class ColorPickerWindow : Window
{
    private const double PanelWidth = 316;
    private const double AnchorGap = 8;
    private const double ShadowMargin = 20;   // 给 DropShadowEffect 留出渲染空间（>= BlurRadius）

    private readonly Grid _surface;
    private readonly Canvas _canvas;
    private readonly Border _root;
    private bool _suppressDeactivateClose;
    private bool _closing;
    private bool _surfacePressed;

    public ColorPickerWindow(ColorPickerPanel picker)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;

        _root = new Border
        {
            Width = PanelWidth,
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(ShadowMargin),
            Child = picker,
            Effect = new DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 0,
                Opacity = 0.3,
                Color = Colors.Black,
            },
        };
        _root.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");

        _canvas = new Canvas();
        _canvas.Children.Add(_root);

        // alpha=1：视觉透明但参与命中测试，点面板外由本窗口消费，不再穿透到下方控件
        _surface = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)),
        };
        _surface.Children.Add(_canvas);
        _surface.MouseLeftButtonDown += OnSurfaceMouseLeftButtonDown;
        _surface.MouseLeftButtonUp += OnSurfaceMouseLeftButtonUp;
        Content = _surface;

        PreviewKeyDown += OnPreviewKeyDown;
        Deactivated += OnDeactivated;

        picker.ScreenPickStarted += () => _suppressDeactivateClose = true;
        picker.ScreenPickFinished += () =>
        {
            _suppressDeactivateClose = false;
            Activate();   // 吸管结束后把焦点还给取色窗口，后续点外部可正常失焦关闭
        };
    }

    /// <summary>覆盖虚拟屏幕，面板右对齐到锚点下方（空间不足翻到上方），显示并播放淡入 + 缩放动画。</summary>
    public void ShowNear(FrameworkElement anchor, Window? owner)
    {
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        double virtualWidth = SystemParameters.VirtualScreenWidth;
        double virtualHeight = SystemParameters.VirtualScreenHeight;
        Width = virtualWidth;
        Height = virtualHeight;

        _root.Measure(new Size(PanelWidth, double.PositiveInfinity));
        double outerWidth = _root.DesiredSize.Width > 0 ? _root.DesiredSize.Width : PanelWidth + ShadowMargin * 2;
        double outerHeight = _root.DesiredSize.Height > 0 ? _root.DesiredSize.Height : 430 + ShadowMargin * 2;

        var dpi = VisualTreeHelper.GetDpi(anchor);
        var screen = anchor.PointToScreen(new Point(0, 0));
        double anchorLeft = screen.X / dpi.DpiScaleX;
        double anchorTop = screen.Y / dpi.DpiScaleY;
        double anchorRight = anchorLeft + anchor.ActualWidth;
        double anchorBottom = anchorTop + anchor.ActualHeight;

        // 面板视觉右边对齐锚点右边；面板顶边距锚点 AnchorGap（坐标相对窗口/虚拟屏幕）
        double panelHeight = outerHeight - ShadowMargin * 2;
        double left = anchorRight - ShadowMargin - PanelWidth - Left;
        double top = anchorBottom + AnchorGap - ShadowMargin - Top;
        if (top + ShadowMargin + panelHeight > virtualHeight)
            top = anchorTop - AnchorGap - ShadowMargin - panelHeight - Top;
        left = Math.Clamp(left, 0, Math.Max(0, virtualWidth - outerWidth));
        top = Math.Clamp(top, 0, Math.Max(0, virtualHeight - outerHeight));
        Canvas.SetLeft(_root, left);
        Canvas.SetTop(_root, top);

        // 先隐藏面板再 Show，避免首帧以不透明度 1 闪一下
        _root.Opacity = 0;
        _root.RenderTransformOrigin = new Point(0.5, 0);
        _root.RenderTransform = new ScaleTransform(0.925, 0.925);

        if (owner is { IsLoaded: true })
            Owner = owner;
        Show();
        PopupIntroAnimator.Play(_root);
    }

    /// <summary>点在面板外围的阴影/留白区域：按下先捕获鼠标并吞掉事件，抬起时再关闭，
    /// 让整次点击在取色窗内消费完，避免按下阶段关窗后同一次点击穿透到下层窗口。</summary>
    private void OnSurfaceMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, _surface))
            return;
        e.Handled = true;
        _surfacePressed = true;
        _surface.CaptureMouse();
    }

    /// <summary>面板外抬起：释放捕获并关闭取色窗（事件已消费，不穿透到下方窗口）。</summary>
    private void OnSurfaceMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_surfacePressed)
            return;
        _surfacePressed = false;
        e.Handled = true;
        if (_surface.IsMouseCaptured)
            _surface.ReleaseMouseCapture();
        CloseOnce();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseOnce();
        }
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (_closing || _suppressDeactivateClose)
            return;
        CloseOnce();
    }

    /// <summary>关闭期间可能再次触发 Deactivated/点击：统一走一次性关闭，避免重复 Close 抛异常。</summary>
    private void CloseOnce()
    {
        if (_closing)
            return;
        _closing = true;
        Close();
    }
}
