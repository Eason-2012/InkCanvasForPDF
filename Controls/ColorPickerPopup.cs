using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;
using InkCanvasForPDF.Services;

namespace InkCanvasForPDF.Controls;

/// <summary>主题色取色器弹层：基于 WPF Popup 承载 <see cref="ColorPickerPanel"/>。
/// StaysOpen=false 时由 WPF Popup 自身捕获鼠标，点外部只关闭弹层且不穿透到下方控件；
/// 全屏吸管期间临时 StaysOpen=true，避免 Popup 因丢捕获/失焦被关闭，吸管结束恢复。</summary>
public sealed class ColorPickerPopup : Popup
{
    private const double PanelWidth = 316;
    private const double AnchorGap = 8;
    private const double ShadowMargin = 20;   // 给 DropShadowEffect 留出渲染空间（>= BlurRadius）

    private const long TouchMouseSignature = 0xFF515700;   // 触摸/笔提升注入鼠标消息的 GetMessageExtraInfo 签名（低 32 位）
    private const long SignatureMask = 0xFFFFFF00;

    private readonly Border _root;
    private bool _touchActive;          // 当前是否有触摸按下在取色弹层内
    private bool _touchOverrideOwned;   // Mouse.OverrideCursor 是否由本弹层设置

    public ColorPickerPopup(ColorPickerPanel picker)
    {
        StaysOpen = false;
        AllowsTransparency = true;
        PopupAnimation = PopupAnimation.None;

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
        _root.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                IsOpen = false;
            }
        };

        // 弹层内触摸光标接管：默认箭头/手形 → 空白，Cross/IBeam 保持（与主窗口触控无光标规则一致）。
        _root.AddHandler(UIElement.PreviewTouchDownEvent, new EventHandler<TouchEventArgs>(OnPreviewTouchDown), true);
        _root.AddHandler(UIElement.PreviewTouchMoveEvent, new EventHandler<TouchEventArgs>(OnPreviewTouchMove), true);
        _root.AddHandler(UIElement.PreviewTouchUpEvent, new EventHandler<TouchEventArgs>(OnPreviewTouchUp), true);
        _root.AddHandler(UIElement.PreviewMouseMoveEvent, new MouseEventHandler(OnPreviewMouseMove), true);
        _root.AddHandler(UIElement.PreviewMouseDownEvent, new MouseButtonEventHandler(OnPreviewMouseDown), true);

        Child = _root;

        Opened += (_, _) => PopupIntroAnimator.Play(_root);
        Closed += (_, _) => ClearTouchCursorOverride();

        // 吸管取色：全屏吸管窗会抢走鼠标捕获/焦点，临时 StaysOpen=true 防弹层自动关闭；
        // 结束后恢复 StaysOpen=false，WPF 会重新建立 Popup 捕获，继续点外部关闭且不穿透。
        picker.ScreenPickStarted += () => StaysOpen = true;
        picker.ScreenPickFinished += () =>
        {
            if (IsOpen)
                StaysOpen = false;
        };
    }

    /// <summary>与旧取色窗一致的对外接口：是否打开 / 关闭 / 在锚点附近打开。</summary>
    public new bool IsVisible => IsOpen;

    public void Close() => IsOpen = false;

    /// <summary>覆盖虚拟屏幕坐标计算：面板右对齐到锚点下方（空间不足翻到上方），以相对锚点偏移打开 Popup。</summary>
    public void ShowNear(FrameworkElement anchor)
    {
        _root.Measure(new Size(PanelWidth, double.PositiveInfinity));
        double outerWidth = _root.DesiredSize.Width > 0 ? _root.DesiredSize.Width : PanelWidth + ShadowMargin * 2;
        double outerHeight = _root.DesiredSize.Height > 0 ? _root.DesiredSize.Height : 430 + ShadowMargin * 2;

        double virtualWidth = SystemParameters.VirtualScreenWidth;
        double virtualHeight = SystemParameters.VirtualScreenHeight;
        var dpi = VisualTreeHelper.GetDpi(anchor);
        var screen = anchor.PointToScreen(new Point(0, 0));
        double anchorLeft = screen.X / dpi.DpiScaleX - SystemParameters.VirtualScreenLeft;
        double anchorTop = screen.Y / dpi.DpiScaleY - SystemParameters.VirtualScreenTop;

        // 面板视觉右边对齐锚点右边；面板顶边距锚点 AnchorGap
        double panelHeight = outerHeight - ShadowMargin * 2;
        double left = anchorLeft + anchor.ActualWidth - ShadowMargin - PanelWidth;
        double top = anchorTop + anchor.ActualHeight + AnchorGap - ShadowMargin;
        if (top + ShadowMargin + panelHeight > virtualHeight)
            top = anchorTop - AnchorGap - ShadowMargin - panelHeight;
        left = Math.Clamp(left, 0, Math.Max(0, virtualWidth - outerWidth));
        top = Math.Clamp(top, 0, Math.Max(0, virtualHeight - outerHeight));

        PlacementTarget = anchor;
        Placement = PlacementMode.Relative;
        HorizontalOffset = left - anchorLeft;
        VerticalOffset = top - anchorTop;
        IsOpen = true;
    }

    private void OnPreviewTouchDown(object? sender, TouchEventArgs e)
    {
        _touchActive = true;
        ApplyTouchCursor(e.GetTouchPoint(_root).Position);
    }

    private void OnPreviewTouchMove(object? sender, TouchEventArgs e)
        => ApplyTouchCursor(e.GetTouchPoint(_root).Position);

    private void OnPreviewTouchUp(object? sender, TouchEventArgs e) => _touchActive = false;

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_touchActive || TouchCursorHider.IsTouchInput || IsTouchMouseMessage())
            ApplyTouchCursor(e.GetPosition(_root));
        else
            ClearTouchCursorOverride();
    }

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_touchActive || TouchCursorHider.IsTouchInput || IsTouchMouseMessage())
            ApplyTouchCursor(e.GetPosition(_root));
        else
            ClearTouchCursorOverride();
    }

    /// <summary>按触摸点元素的光标决定 OverrideCursor：默认箭头/手形/null → 空白；
    /// Cross / IBeam 等非默认非手形 → 原样保留并强制显示。</summary>
    private void ApplyTouchCursor(Point positionInRoot)
    {
        var hit = _root.InputHitTest(positionInRoot) as DependencyObject;
        Cursor? cursor = ResolveEffectiveCursor(hit);
        if (cursor == null || ReferenceEquals(cursor, Cursors.Arrow) || ReferenceEquals(cursor, Cursors.Hand))
            cursor = Cursors.None;
        if (!ReferenceEquals(Mouse.OverrideCursor, cursor))
        {
            Mouse.OverrideCursor = cursor;
            _touchOverrideOwned = true;
        }
    }

    /// <summary>沿视觉/逻辑树找最近的 Cursor；TextBoxBase 内部光标为 IBeam（属性 Cursor 为 null）。</summary>
    private Cursor? ResolveEffectiveCursor(DependencyObject? hit)
    {
        for (DependencyObject? d = hit; d != null; d = GetParent(d))
        {
            if (d is TextBoxBase)
                return Cursors.IBeam;
            if (d is FrameworkElement fe && fe.Cursor != null)
                return fe.Cursor;
            if (ReferenceEquals(d, _root))
                break;
        }
        return null;
    }

    private static DependencyObject? GetParent(DependencyObject d)
    {
        if (d is Visual || d is Visual3D)
            return VisualTreeHelper.GetParent(d);
        if (d is ContentElement ce)
            return ContentOperations.GetParent(ce) ?? (ce as FrameworkContentElement)?.Parent;
        return LogicalTreeHelper.GetParent(d);
    }

    private void ClearTouchCursorOverride()
    {
        if (!_touchOverrideOwned)
            return;
        _touchOverrideOwned = false;
        if (Mouse.OverrideCursor != null)
            Mouse.OverrideCursor = null;
    }

    private static bool IsTouchMouseMessage()
    {
        long extra = unchecked((long)GetMessageExtraInfo().ToInt64());
        return (extra & SignatureMask) == TouchMouseSignature;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetMessageExtraInfo();
}
