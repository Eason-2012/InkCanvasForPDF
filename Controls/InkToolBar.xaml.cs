#nullable disable warnings

using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Ink;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using InkCanvasForPDF.Services;
using InkCanvasForPDF.ViewModels;

namespace InkCanvasForPDF.Controls;

/// <summary>墨迹浮动栏（XAML 由用户拷贝的 ICA 屏幕批注浮动栏转换；事件后置整体在此）。
/// 激活态沿用 ICA HideSubPanels；主题切换移植 ICA CheckColorTheme；面板静态定位（右缘距窗口右缘 16px、底缘距浮动栏顶 16px）。</summary>
public partial class InkToolBar : System.Windows.Controls.UserControl
{
    /// <summary>"文字注释"开关当前状态（true=显示文字，小圆条不出现）。</summary>
    private bool _floatBarTextVisible = true;
    private bool _inkToolHooked;   //「图形」高亮订阅防重复挂接（Loaded 可能多次触发）

    /// <summary>最近一次选中态模式（mouse/pen/color/eraser），供文字注释切换后幂等重刷。</summary>
    private string? _lastMode;

    /// <summary>选中项的移入叠加色（随主题刷新：浅 8% 黑 / 深 13% 白）。</summary>
    private Brush _hoverOverlayBrush = Brushes.Transparent;

    /// <summary>墨迹菜单控件是否已全部创建完成（XAML 加载期 Slider 赋 Value 会触发 ValueChanged，此时后续控件尚为 null）。</summary>
    private bool _paletteReady;

    /// <summary>墨迹菜单顶部开关回填/互同步重入守卫（程序化改 IsOn 不写回 VM/设置）。</summary>
    private bool _syncingInkToggles;

    public InkToolBar()
    {
        InitializeComponent();
        _paletteReady = true;   // 之后的事件才是真实用户操作/程序回填
        // 墨迹选项 Popup 定位：水平居中于 PlacementTarget（墨迹按钮）；工具栏在底部时悬于其上方 8px，
        // 在顶部时改为悬于其下方 8px（菜单向下飞出）；PopupPrimaryAxis.Vertical 让屏幕边缘自动翻转
        PenPalette.CustomPopupPlacementCallback =
            (popupSize, targetSize, offset) => PalettePlacement(popupSize, targetSize);
        // 关闭即摘除"点外关闭"挂接（挂接在打开时进行）
        PenPalette.Closed += PenPalette_Closed;
        // 橡皮选项 Popup 定位（与 PenPalette 完全一致：水平居中于橡皮按钮，方向随工具栏位置）
        EraserPalette.CustomPopupPlacementCallback =
            (popupSize, targetSize, offset) => PalettePlacement(popupSize, targetSize);
        // FlyIn 启动时机同 PenPalette（Opened 后经 Dispatcher（Loaded 优先级），首开播放完整）
        EraserPalette.Opened += (_, _) =>
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(FlyInEraserPalette));
        // 关闭即摘除"点外关闭"挂接（挂接在打开时进行；两个菜单都关着才真摘）
        EraserPalette.Closed += PenPalette_Closed;
        // 滑动清空滑块回弹变换（拖动/回弹动画统一作用于该 Transform）
        ClearInkThumb.RenderTransform = _clearInkTransform;
        // 墨迹预览尺寸变化（Popup 首次布局/窗口缩放）→ 按新尺寸重建笔迹
        PreviewInkHard.SizeChanged += (_, _) => RefreshInkPreview();
        PreviewInkSoft.SizeChanged += (_, _) => RefreshInkPreview();
        PreviewInkHighlighter.SizeChanged += (_, _) => RefreshInkPreview();
        PreviewInkLaser.SizeChanged += (_, _) => RefreshInkPreview();
        // 图形面板 Popup 定位（同 PenPalette：水平居中于图形按钮，方向随工具栏位置）
        ShapePalette.CustomPopupPlacementCallback =
            (popupSize, targetSize, offset) => PalettePlacement(popupSize, targetSize);
        // FlyIn 启动时机同 PenPalette（Opened 后经 Dispatcher（Loaded 优先级），首开播放完整）
        ShapePalette.Opened += (_, _) =>
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(FlyInShapePalette));
        // 关闭即摘除图形面板"点外关闭"挂接（挂接在打开时进行）
        ShapePalette.Closed += (_, _) => UnhookShapePanelOutsideClose();
        // FlyIn 在 Popup.Opened 后经 Dispatcher（Loaded 优先级）再启动：Popup 首次打开时子树尚未完成
        // 加载/呈现，若在 IsOpen=true 同帧启动 Storyboard，150ms 时钟已走，等首帧呈现动画已过半
        // → "第一次播放不完全"。初态（暗+偏下）已在打开前预设，此处只需等就绪后启动动画。
        PenPalette.Opened += (_, _) =>
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(FlyInPalette));
        // 主题切换联动：非彩色模式下按新主题重刷工具栏底色，并按当前工具刷新选中高亮色（深浅色叠加结果不同）
        Services.ThemeService.ThemeChanged += () =>
        {
            ApplyBarBackground(Vm?.Settings.IsColorfulViewboxFloatingBar ?? false,
                               Vm?.Settings.FloatingBarOpacity ?? 0.75);
            UpdateBoardToolState(Vm?.InkTool.ActiveTool switch
            {
                InkToolMode.Pen => "pen",
                InkToolMode.Eraser => "eraser",
                _ => "mouse"
            });
            ApplyShapeHintColor();   // 图形面板提示文字：浅 #666666 / 深 #AAAAAA
        };
        // 定位重算：宿主/栏尺寸任何变化（窗口缩放、缩放滑块、布局完成）都重新摆放栏
        Loaded += (_, _) => ReapplyPlacement();
        SizeChanged += (_, _) => ReapplyPlacement();
        FloatingBarHitHost.SizeChanged += (_, _) => ReapplyPlacement();
                Loaded += (_, _) =>
            {
                // 启动恢复 + 文档打开回读共用回填（MainViewModel 构造 / ApplyDocumentMenuState 已装入记忆值）
                if (Vm is { } vm)
                {
                    RestoreMenuControlsFromVm();
                    ApplyShapeHintColor();   // 图形面板提示文字初始颜色按当前主题
                    // 「图形」高亮与 VM 同步（对齐画板）：仅选中形状时高亮图形按钮，退出形状模式按当前工具复位
                    if (!_inkToolHooked)
                    {
                        _inkToolHooked = true;
                        vm.InkTool.PropertyChanged += (_, e) =>
                        {
                            // 设置页/画板改墨迹纠正开关 → 两个页签的开关镜像 VM 实际值（程序化赋同值不回环）
                            if (e.PropertyName == nameof(InkToolViewModel.IsInkToShapeEnabled))
                            {
                                bool on = Vm?.InkTool.IsInkToShapeEnabled ?? false;
                                _syncingInkToggles = true;
                                ToggleSwitchInkToShapeHard.IsOn = on;
                                ToggleSwitchInkToShapeSoft.IsOn = on;
                                _syncingInkToggles = false;
                                return;
                            }
                            if (e.PropertyName != nameof(InkToolViewModel.ShapeDrawMode)) return;
                            // 图形面板选中态：选中项强调色圆角底+图标反色，归 0 全部复位
                            UpdateShapeItemHighlight(Vm?.InkTool.ShapeDrawMode ?? 0);
                            if ((Vm?.InkTool.ShapeDrawMode ?? 0) != 0)
                                UpdateBoardToolState("shape");
                            else
                                UpdateBoardToolState(Vm?.InkTool.ActiveTool switch
                                {
                                    InkToolMode.Pen => "pen",
                                    InkToolMode.Eraser => "eraser",
                                    _ => "mouse"
                                });
                        };
                    }
                }
                ApplyPaletteColors();   // 色块 + 光谱中心色 + 当前色勾标一并恢复
                UpdateBoardToolState("mouse");   // 首次加载高亮"鼠标"（默认即浏览模式，ICA 未做但需要）
            };
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    // ══════════ 定位（宿主铺满整窗，栏位置由代码算 Margin 驱动）══════════

    private int _placementPosition = 5;          // 0 左上、1 中上、2 右上、3 左下、4 中下、5 右下
    private double _placementSideMargin = 16;    // 左/右预设下距窗口对应侧
    private double _placementVerticalMargin = 16; // 上/下预设下距窗口对应侧

    /// <summary>墨迹栏在页面顶部（预设 0/1/2）时弹出菜单/面板改为向下飞出，底部保持向上飞出。</summary>
    private bool PaletteBelow => _placementPosition is 0 or 1 or 2;

    /// <summary>菜单/面板 Popup 定位：水平居中于按钮；顶部工具栏向下（按钮下方 8px），底部向上（按钮上方 8px）。</summary>
    private CustomPopupPlacement[] PalettePlacement(Size popupSize, Size targetSize)
    {
        double x = targetSize.Width / 2 - popupSize.Width / 2;
        double y = PaletteBelow ? targetSize.Height + 8 : -popupSize.Height - 8;
        return new[] { new CustomPopupPlacement(new Point(x, y), PopupPrimaryAxis.Vertical) };
    }

    /// <summary>面板滑入动画初态 Y：顶部工具栏向下展开为负高度，底部保持正高度（旧的从下方滑入）。</summary>
    private double PaletteInitialOffset(double height) => PaletteBelow ? -height : height;

    /// <summary>记录目标预设位置与边距并立即重算栏位置（位置 0~5，边距按预设作用于左/右或上/下）。</summary>
    public void ApplyPlacement(int position, double sideMargin, double verticalMargin)
    {
        _placementPosition = Math.Clamp(position, 0, 5);
        _placementSideMargin = Math.Max(0, sideMargin);
        _placementVerticalMargin = Math.Max(0, verticalMargin);
        ReapplyPlacement();
    }

    /// <summary>按预设位置把栏摆到宿主对应角落/中央：实测主 Border 视觉左上/右下角锚定边距；
    /// 右/下恒为大负值留呼吸空间，使墨迹选项面板的负 Margin 伸出栏外的部分始终落在宿主范围内（可渲染、可命中）。</summary>
    private void ReapplyPlacement()
    {
        double w = ViewboxFloatingBar.ActualWidth;
        double h = ViewboxFloatingBar.ActualHeight;
        if (w < 1 || h < 1 || ActualWidth < 1 || ActualHeight < 1)
            return;   // 尚未布局：SizeChanged/Loaded 钩子会在布局完成后再次触发

        // 实测主 Border 视觉左上/右下角（含 Viewbox 内部缩放与缩放设置的 LayoutTransform），
        // 减去当前 Margin 平移得到与 Margin 无关的锚定常量 K：
        // 旧算法 w 不含 LayoutTransform 缩放且 Left 对齐以左上为锚放大，缩放 >100% 时栏飞出窗口；
        // 同时天然补偿内部 Margin 造成的视觉偏差。
        double kxLeft = 0, kyTop = 0, kxRight = w, kyBottom = h, visualW = w;   // 兜底：TransformToVisual 不可用时退回旧算法
        if (BorderFloatingBarMainControls.Parent is not null)
        {
            var toSelf = BorderFloatingBarMainControls.TransformToVisual(this);
            if (toSelf.TryTransform(new Point(0, 0), out var tl) &&
                toSelf.TryTransform(
                    new Point(BorderFloatingBarMainControls.ActualWidth,
                              BorderFloatingBarMainControls.ActualHeight), out var br))
            {
                kxLeft = tl.X - FloatingBarHitHost.Margin.Left;
                kyTop = tl.Y - FloatingBarHitHost.Margin.Top;
                kxRight = br.X - FloatingBarHitHost.Margin.Left;
                kyBottom = br.Y - FloatingBarHitHost.Margin.Top;
                visualW = br.X - tl.X;
            }
        }

        double left;
        if (_placementPosition is 0 or 3)          // 左侧预设
            left = Math.Max(0, _placementSideMargin - kxLeft);
        else if (_placementPosition is 1 or 4)     // 水平居中
            left = Math.Max(0, (ActualWidth - visualW) / 2 - kxLeft);
        else                                       // 右侧预设
            left = Math.Max(0, ActualWidth - _placementSideMargin - kxRight);

        double top = _placementPosition is 0 or 1 or 2
            ? Math.Max(0, _placementVerticalMargin - kyTop)                    // 顶部预设
            : Math.Max(0, ActualHeight - _placementVerticalMargin - kyBottom); // 底部预设

        FloatingBarHitHost.Margin = new Thickness(left, top, -2000, -200);
    }

    /// <summary>把当前墨迹选项写入内存：菜单记忆字段（墨迹类型/颜色/粗细/不透明度/亮暗系/多指书写）不入
    /// Settings.json，随文档关闭写入 per-PDF 墨迹库 view_state；SettingsService.Save 只落笔锋/抬笔纠正等设置页共享项。</summary>
    private void SaveInkOptions()
    {
        if (Vm is not { } vm) return;
        var t = vm.InkTool;
        vm.Settings.InkType = (int)t.InkType;
        // 活动类型的值直接以活动值覆盖对应存储字段（硬/软笔共用，改完即存）
        switch (t.InkType)
        {
            case InkPenType.Hard:
            case InkPenType.Soft:
                vm.Settings.PenColor = t.InkColor;
                vm.Settings.PenWidth = t.InkWidth;
                break;
            case InkPenType.Highlighter:
                vm.Settings.HighlighterColor = t.InkColor;
                vm.Settings.HighlighterWidth = t.InkWidth;
                break;
            case InkPenType.Laser:
                vm.Settings.LaserColor = t.InkColor;
                vm.Settings.LaserWidth = t.InkWidth;
                break;
        }
        vm.Settings.InkStyle = t.InkStyle;   // 笔锋全局共享
        vm.Settings.IsInkToShapeEnabled = t.IsInkToShapeEnabled;   // 墨迹纠正全局共享
        vm.Settings.IsMultiFingerInkEnabled = t.IsMultiFingerInk;   // 多指书写全局共享
        vm.Settings.InkAlpha = t.InkAlpha;
        var custom = t.CustomPenColor;
        vm.Settings.CustomPenColor = $"#{custom.R:X2}{custom.G:X2}{custom.B:X2}";
        SettingsService.Save(vm.Settings);
    }

    /// <summary>图形菜单置顶状态（供文档关闭时写入 view_state 的 pdf_shape_pinned）。</summary>
    internal bool ShapePanelPinned => _shapePanelPinned;

    /// <summary>文档打开时应用持久化的图形菜单置顶状态（赋字段 + 同步图钉字形）。</summary>
    internal void ApplyShapePinned(bool pinned)
    {
        _shapePanelPinned = pinned;
        BorderDrawShapePin.Glyph = pinned ? "\uE718" : "\uE77a";
    }

    /// <summary>把墨迹菜单 UI 回填到 VM 当前实际值（页签/粗细与不透明度滑块/多指书写开关/亮暗系色板勾标）。
    /// 启动 Loaded 与文档打开回读（RestoreInkData）共用；页签先摘处理器防触发页签切换回写。</summary>
    internal void RestoreMenuControlsFromVm()
    {
        if (Vm is not { } vm) return;
        // Pivot 页签按记忆的墨迹类型落位（先摘掉处理器避免触发页签切换回写）
        PivotInk.SelectionChanged -= PivotInk_SelectionChanged;
        PivotInk.SelectedIndex = (int)vm.InkTool.InkType;
        PivotInk.SelectionChanged += PivotInk_SelectionChanged;
        SyncActiveTabControls();
        // 三个页签的多指书写开关同步到 VM 实际值（随文档记忆）
        _syncingInkToggles = true;
        ToggleSwitchMultiFingerHard.IsOn = vm.InkTool.IsMultiFingerInk;
        ToggleSwitchMultiFingerSoft.IsOn = vm.InkTool.IsMultiFingerInk;
        ToggleSwitchMultiFingerHighlighter.IsOn = vm.InkTool.IsMultiFingerInk;
        ToggleSwitchMultiFingerLaser.IsOn = vm.InkTool.IsMultiFingerInk;
        // 两个页签（硬笔/软笔）的墨迹纠正开关同步到 VM 实际值（全局共享；荧光笔无此项）
        ToggleSwitchInkToShapeHard.IsOn = vm.InkTool.IsInkToShapeEnabled;
        ToggleSwitchInkToShapeSoft.IsOn = vm.InkTool.IsInkToShapeEnabled;
        _syncingInkToggles = false;
        ApplyPaletteColors();   // 固定色板/光谱中心色/勾标按当前记忆重绘
    }

    /// <summary>把 VM 当前活动值回填到当前页签的控件（笔锋下拉/粗细滑块；荧光笔页签为不透明度+粗细）。
    /// 程序化赋值触发的事件按同值幂等回写。页签切换与启动恢复共用。</summary>
    private void SyncActiveTabControls()
    {
        if (Vm is not { } vm)
            return;
        switch (PivotInk.SelectedIndex)
        {
            case 0:
                InkWidthSliderHard.Value = vm.InkTool.InkWidth;
                break;
            case 1:
                InkWidthSliderSoft.Value = vm.InkTool.InkWidth;
                break;
            case 2:
                InkAlphaSlider.Value = vm.InkTool.InkAlpha;
                InkHighlighterWidthSlider.Value = vm.InkTool.InkWidth;
                break;
            case 3:
                InkWidthSliderLaser.Value = vm.InkTool.InkWidth;
                break;
        }
        UpdateWidthDots();
        RefreshInkPreview();
    }

    /// <summary>设置浮动工具栏是否显示文字注释（抄 ICA isEnableDisPlayFloatBarText + MW_SettingsToLoad）：
/// 切换母开关 FloatBarSelectIconTextBlock.Visibility（其余按钮文字已绑定其 Visibility 自动跟随）；
/// 图标高度按 ICA 切换——显示文字=22（给文字让位），隐藏=32（撑满按钮，蓝区=全按钮高）；
/// 撤销仅调 Margin（ICA 做法）。图标栈无固定高，由按钮内容自动垂直居中（与撤销一致）。</summary>
public void ApplyFloatBarText(bool show)
{
    _floatBarTextVisible = show;
    FloatBarSelectIconTextBlock.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

    if (Icon_Mouse is { } m) m.Height = show ? 22 : 32;
    if (Icon_Pen is { } p) p.Height = show ? 22 : 32;
    if (Icon_Eraser1 is { } e) e.Height = show ? 22 : 32;
    if (Icon_Undo is { } u) u.Margin = show ? new Thickness(0, 1.5, 0, -1.5) : new Thickness(0);

    // 小圆条可见性依赖"文字注释"开关：重刷一次选中态（幂等）
    if (_lastMode is { } mode)
        UpdateBoardToolState(mode);
}

    /// <summary>应用墨迹栏背景（设置"显示背景色"+"透明度"+ 主题联动）：彩色=ICA 渐变画刷（固定 alpha）；
    /// 否则=当前主题 FloatBarBackground 画刷 Clone 后按 opacity 设背景半透明（图标不受影响）。
    /// （缩放/边距由 MainWindow 统一设置。）</summary>
    public void ApplyBarBackground(bool colorful, double opacity)
    {
        if (colorful)
        {
            var gradientBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1)
            };
            gradientBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x95, 0x80, 0xB0, 0xFF), 0));
            gradientBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x95, 0xC0, 0xFF, 0xC0), 1));
            BorderFloatingBarMainControls.Background = gradientBrush;
        }
        else
        {
            if ((Brush)FindResource("FloatBarBackground") is not { } baseBrush)
                return;
            var brush = baseBrush.Clone();
            brush.Opacity = Math.Clamp(opacity, 0, 1);
            BorderFloatingBarMainControls.Background = brush;
        }

        // 彩色渐变背景为浅色系（ICA 固定蓝→绿渐变）：即使深色模式，图标/文字也保持黑色保证可读；
        // 非彩色时回落到当前主题的 FloatBarForeground（主题切换会重新走到这里）。
        // 弹窗（PenPalette）内部仍用 FloatBarForeground，不受此覆盖影响。
        Resources["FloatBarIconForeground"] = colorful
            ? new SolidColorBrush(Colors.Black)
            : (SolidColorBrush)FindResource("FloatBarForeground");

        // 移入/按下色：彩色模式恢复 ICA 最早版本（深色青 #2200CDCD/#4400CDCD，浅色白透明）；
        // 非彩色时移除覆盖，回落 Theme/Light-Dark.xaml 的中性色（深色 #22FFFFFF/#44FFFFFF）。
        if (colorful)
        {
            Resources["FloatBarButtonBackgroundPointerOverKey"] = Services.ThemeService.IsDark
                ? (Color)ColorConverter.ConvertFromString("#2200CDCD")
                : (Color)ColorConverter.ConvertFromString("#66FFFFFF");
            Resources["FloatBarButtonButtonBackgroundPressedKey"] = Services.ThemeService.IsDark
                ? (Color)ColorConverter.ConvertFromString("#4400CDCD")
                : (Color)ColorConverter.ConvertFromString("#99FFFFFF");
        }
        else
        {
            Resources.Remove("FloatBarButtonBackgroundPointerOverKey");
            Resources.Remove("FloatBarButtonButtonBackgroundPressedKey");
        }
        UpdateBoardToolState(_lastMode);   // 彩色开关切换/主题变化后同步刷新选中色与圆条（_lastMode 为 null 时跳过）
        UpdateShapeItemHighlight(Vm?.InkTool.ShapeDrawMode ?? 0);   // 主题切换：未选中图标回主题色、选中图标保持反色
    }

    /// <summary>激活态：复位 3 个工具图标区，再给当前工具加勾选底纹（圆角 5 = 外浮动栏一致）+ Opacity 0.99。
    /// 灰区画在 CheckBorder 上（hover 不被按钮模板覆盖）；隐藏文字时图标撑满按钮，底部叠加强调色小圆条。</summary>
    private void UpdateBoardToolState(string? mode)
    {
        _lastMode = mode;
        MouseCheckBorder.Background = Brushes.Transparent;
        MouseCheckBorder.Opacity = 1;
        MouseCheckBorder.Resources.Remove("FloatBarIconForeground");
        MouseAccentPill.Visibility = Visibility.Collapsed;
        PenCheckBorder.Background = Brushes.Transparent;
        PenCheckBorder.Opacity = 1;
        PenCheckBorder.Resources.Remove("FloatBarIconForeground");
        PenAccentPill.Visibility = Visibility.Collapsed;
        EraserCheckBorder.Background = Brushes.Transparent;
        EraserCheckBorder.Opacity = 1;
        EraserCheckBorder.Resources.Remove("FloatBarIconForeground");
        EraserAccentPill.Visibility = Visibility.Collapsed;
        ShapeCheckBorder.Background = Brushes.Transparent;
        ShapeCheckBorder.Opacity = 1;
        ShapeCheckBorder.Resources.Remove("FloatBarIconForeground");
        ShapeAccentPill.Visibility = Visibility.Collapsed;
        SelectCheckBorder.Background = Brushes.Transparent;
        SelectCheckBorder.Opacity = 1;
        SelectCheckBorder.Resources.Remove("FloatBarIconForeground");
        SelectAccentPill.Visibility = Visibility.Collapsed;
        if (mode != "pen" && mode != "color")
            PopupFlyAnimator.FlyOut(PenPalette, PenPaletteRoot);

        // 选中色按状态分层：
        // ①彩色背景（ICA 最早版本；彩色栏深浅主题观感一致，恒用浅色值）：亮 #88CAED
        // ②开文字注释：强调色 50% 混白（浅）/混黑（深）
        bool colorful = Vm?.Settings.IsColorfulViewboxFloatingBar ?? false;
        Color check;
        if (colorful)
            check = Color.FromRgb(0x88, 0xCA, 0xED);
        else if (_floatBarTextVisible)
        {
            // 开文字注释：纯强调色实色（不再与白/黑混 50%）
            check = (Color)ColorConverter.ConvertFromString(Vm?.Settings.AccentColor ?? "#005FB0");
        }
        else
            check = Services.ThemeService.IsDark ? Color.FromRgb(0x52, 0x52, 0x52)
                                                 : Color.FromRgb(0xE2, 0xE5, 0xE9);
        var pillVisible = !_floatBarTextVisible && !colorful ? Visibility.Visible : Visibility.Collapsed;
        // 选中色画刷：恒为实心，不跟随栏不透明度（栏透明度只作用于背景画刷）；
        // CheckBorder.Opacity=0.99 仅激活态合成约定，视觉≈1。
        var checkBrush = new SolidColorBrush(check);
        // 纯强调色选中态（开文字注释、非彩色）：选中项图标/文字反色——浅色主题显白、深色主题显黑。
        // 经 CheckBorder.Resources 本地覆盖 FloatBarIconForeground，其子树 DynamicResource（图标+文字）优先命中；
        // 复位段 Resources.Remove 即恢复主题前景。
        var invertedIconBrush = !colorful && _floatBarTextVisible
            ? new SolidColorBrush(Services.ThemeService.IsDark ? Colors.Black : Colors.White)
            : null;
        // 选中项的移入反馈：选中底色不透明盖住按钮模板移入背景，故用叠加层（选中底色之上、图标之下）
        _hoverOverlayBrush = new SolidColorBrush(Services.ThemeService.IsDark
            ? Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x14, 0x00, 0x00, 0x00));
        MouseHoverOverlay.Visibility = Visibility.Collapsed;
        PenHoverOverlay.Visibility = Visibility.Collapsed;
        EraserHoverOverlay.Visibility = Visibility.Collapsed;
        switch (mode)
        {
            case "mouse":
                MouseCheckBorder.Background = checkBrush;
                MouseCheckBorder.Opacity = 0.99;
                if (invertedIconBrush != null)
                    MouseCheckBorder.Resources["FloatBarIconForeground"] = invertedIconBrush;
                MouseAccentPill.Visibility = pillVisible;
                break;
            case "pen":
            case "color":
                PenCheckBorder.Background = checkBrush;
                PenCheckBorder.Opacity = 0.99;
                if (invertedIconBrush != null)
                    PenCheckBorder.Resources["FloatBarIconForeground"] = invertedIconBrush;
                PenAccentPill.Visibility = pillVisible;
                break;
            case "eraser":
                EraserCheckBorder.Background = checkBrush;
                EraserCheckBorder.Opacity = 0.99;
                if (invertedIconBrush != null)
                    EraserCheckBorder.Resources["FloatBarIconForeground"] = invertedIconBrush;
                EraserAccentPill.Visibility = pillVisible;
                break;
            case "shape":
                ShapeCheckBorder.Background = checkBrush;
                ShapeCheckBorder.Opacity = 0.99;
                if (invertedIconBrush != null)
                    ShapeCheckBorder.Resources["FloatBarIconForeground"] = invertedIconBrush;
                ShapeAccentPill.Visibility = pillVisible;
                break;
            case "select":
                SelectCheckBorder.Background = checkBrush;
                SelectCheckBorder.Opacity = 0.99;
                if (invertedIconBrush != null)
                    SelectCheckBorder.Resources["FloatBarIconForeground"] = invertedIconBrush;
                SelectAccentPill.Visibility = pillVisible;
                break;
        }
    }

    /// <summary>选中项悬停反馈：仅当该按钮是当前选中工具时显示叠加层（未选中项由按钮模板负责）。</summary>
    private void ToolButton_MouseEnter(object sender, MouseEventArgs e)
        => SetHoverOverlay((Border)((System.Windows.Controls.Button)sender).Content, true);

    private void ToolButton_MouseLeave(object sender, MouseEventArgs e)
        => SetHoverOverlay((Border)((System.Windows.Controls.Button)sender).Content, false);

    private void SetHoverOverlay(Border checkBorder, bool hovered)
    {
        var overlay = checkBorder == MouseCheckBorder ? MouseHoverOverlay
            : checkBorder == PenCheckBorder ? PenHoverOverlay
            : checkBorder == EraserCheckBorder ? EraserHoverOverlay
            : checkBorder == ShapeCheckBorder ? ShapeHoverOverlay
            : checkBorder == SelectCheckBorder ? SelectHoverOverlay
            : null;
        if (overlay == null) return;
        var m = _lastMode;
        bool selected = m != null && ((checkBorder == MouseCheckBorder && m == "mouse") ||
                                      (checkBorder == PenCheckBorder && (m == "pen" || m == "color")) ||
                                      (checkBorder == EraserCheckBorder && m == "eraser") ||
                                      (checkBorder == ShapeCheckBorder && m == "shape") ||
                                      (checkBorder == SelectCheckBorder && m == "select"));
        if (hovered && selected)
        {
            overlay.Background = _hoverOverlayBrush;
            overlay.Visibility = Visibility.Visible;
        }
        else
        {
            overlay.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>鼠标（浏览/滚动）模式。</summary>
    private void CursorIcon_Click(object sender, RoutedEventArgs e)
    {
        Vm?.InkTool.SetActiveTool(InkToolMode.None);
        UpdateBoardToolState("mouse");
    }

    /// <summary>批注按钮：未激活→切批注模式；已激活→切换墨迹选项 Popup（照 ICA：Popup 开关，位置由 Custom 回调一步算定）。
    /// 形状模式选中时：点批注=切换回普通批注模式（不弹墨迹菜单），形状面板一并关闭。</summary>
    private void PenIcon_Click(object sender, RoutedEventArgs e)
    {
        // 形状模式选中（面板可能已被自动隐藏，须按 ShapeDrawMode 判断）：点批注=退出形状回普通批注
        bool exitingShape = (Vm?.InkTool.ShapeDrawMode ?? 0) != 0 || ShapePalette.IsOpen;
        if (exitingShape)
        {
            CollapseBorderDrawShape();
            if (Vm is { } vm0)
            {
                vm0.InkTool.IsShapeLongPressSelected = false;
                vm0.InkTool.ShapeDrawMode = 0;   // 通知 EditingMode 绑定回到 Ink
            }
        }

        if (Vm?.InkTool.ActiveTool != InkToolMode.Pen)
        {
            Vm?.InkTool.SetActiveTool(InkToolMode.Pen);
            UpdateBoardToolState("pen");
        }
        else if (exitingShape)
        {
            UpdateBoardToolState("pen");   // 从形状切回普通批注：仅复位高亮（shape→pen），不弹墨迹菜单
        }
        else if (PenPalette.IsOpen && !PopupFlyAnimator.IsClosing(PenPalette))
        {
            PopupFlyAnimator.FlyOut(PenPalette, PenPaletteRoot);
        }
        else
        {
            // 滑出动画进行中再点按钮：中止滑出立即关闭后重开（避免 150ms 内点击无反应的死点）
            if (PopupFlyAnimator.IsClosing(PenPalette))
                PopupFlyAnimator.AbortFlyOut(PenPalette);
            // 面板跟随浮动栏缩放档（Popup 不在 Viewbox 内，需自行应用），再乘 0.6 让菜单小一号
            double s = ViewboxFloatingBarScaleTransform.ScaleX * 0.65;
            PenPaletteRoot.LayoutTransform = new ScaleTransform(s, s);
            PenPalette.PlacementTarget = BtnPen;
            // 互斥：打开墨迹菜单时关掉橡皮菜单（避免双菜单叠加）
            if (EraserPalette.IsOpen)
                PopupFlyAnimator.FlyOut(EraserPalette, EraserPaletteRoot);
            // 打开前预设动画初态（纯滑入：整块位于终点下方，150ms EaseOut 由快到慢滑入）：
            // Popup 首帧呈现（可能晚于打开）时即为动画起点，不闪终态；Opacity 恒 1 无淡入
            PopupFlyAnimator.EnsureMeasured(PenPaletteRoot);   // 首开 ActualHeight=0：先同步布局取真实高度
            PenPaletteRoot.RenderTransform = new TranslateTransform(0, PaletteInitialOffset(PenPaletteRoot.ActualHeight));
            PenPaletteRoot.RenderTransformOrigin = new Point(0.5, 1);
            PenPalette.IsOpen = true;   // FlyIn 由 Opened 事件经 Dispatcher 启动（见构造器）
            HookOutsideClose();   // 点外关闭（墨迹按钮自身豁免，toggle 不受影响）
        }
    }

    // ────────── 墨迹选项菜单关闭（点外关闭；色块/多指书写/抬笔纠正在各自处理器里关）──────────

    /// <summary>窗口失去焦点时关闭墨迹菜单与图形菜单（MainWindow.Deactivated 调用；
    /// 自定义取色窗打开期间主窗口失焦属预期，保留墨迹菜单不关；其余失焦播 150ms 滑出动画后真正关闭，
    /// Closed 事件自行摘除点外挂接）。</summary>
    public void CloseMenusOnDeactivate()
    {
        if (!_penColorPickerOpen)
            PopupFlyAnimator.FlyOut(PenPalette, PenPaletteRoot);
        PopupFlyAnimator.FlyOut(EraserPalette, EraserPaletteRoot);
        PopupFlyAnimator.FlyOut(ShapePalette, BorderDrawShape);
    }

    /// <summary>宿主窗口外点关闭挂接：PreviewMouseDown + handledEventsToo 覆盖一切点击（含已被处理的）。
    /// 显式转 MouseButtonEventHandler：方法组会被推断为 Action&lt;,&gt;，AddHandler 运行时抛"处理程序类型不匹配"。
    /// 另挂 PreviewTouchDown：触摸被 InkCanvas 处理后会抑制"触摸→鼠标"提升，只挂鼠标事件时触摸点外不关闭。
    /// 幂等挂接（点外关闭同时管墨迹/橡皮两个菜单，只挂一次）。</summary>
    private bool _outsideCloseHooked;

    private void HookOutsideClose()
    {
        if (_outsideCloseHooked) return;
        if (Window.GetWindow(BtnPen) is { } w)
        {
            w.AddHandler(UIElement.PreviewMouseDownEvent, (MouseButtonEventHandler)OutsideCloseHandler, true);
            w.AddHandler(UIElement.PreviewTouchDownEvent, (EventHandler<TouchEventArgs>)OutsideCloseTouchHandler, true);
            _outsideCloseHooked = true;
        }
    }

    /// <summary>任一菜单 Closed 时调用：墨迹/橡皮菜单都已关着才摘除点外挂接。</summary>
    private void PenPalette_Closed(object? sender, EventArgs e)
    {
        if (!PenPalette.IsOpen && !EraserPalette.IsOpen)
            UnhookOutsideClose();
    }

    private void UnhookOutsideClose()
    {
        if (!_outsideCloseHooked) return;
        if (Window.GetWindow(BtnPen) is { } w)
        {
            w.RemoveHandler(UIElement.PreviewMouseDownEvent, (MouseButtonEventHandler)OutsideCloseHandler);
            w.RemoveHandler(UIElement.PreviewTouchDownEvent, (EventHandler<TouchEventArgs>)OutsideCloseTouchHandler);
        }
        _outsideCloseHooked = false;
    }

    private void OutsideCloseHandler(object sender, MouseButtonEventArgs e)
        => CloseToolbarMenusOutside(e.OriginalSource as DependencyObject);

    /// <summary>触摸版点外关闭入口：与鼠标版共用同一判定体。</summary>
    private void OutsideCloseTouchHandler(object? sender, TouchEventArgs e)
        => CloseToolbarMenusOutside(e.OriginalSource as DependencyObject);

    /// <summary>点外关闭判定体（鼠标/触摸共用）。</summary>
    private void CloseToolbarMenusOutside(DependencyObject? d)
    {
        bool penOpen = PenPalette.IsOpen;
        bool eraserOpen = EraserPalette.IsOpen;
        if (!penOpen && !eraserOpen)
        {
            UnhookOutsideClose();
            return;
        }
        if (d == null) return;
        // 点在墨迹面板内或墨迹按钮上不关（按钮留给 PenIcon_Click 自己 toggle）；橡皮同理
        if (penOpen && !IsDescendantOf(d, PenPaletteRoot) && !IsDescendantOf(d, BtnPen))
        {
            PopupFlyAnimator.FlyOut(PenPalette, PenPaletteRoot);   // 滑出动画幂等，重复点外不叠加
        }
        if (eraserOpen && !IsDescendantOf(d, EraserPaletteRoot) && !IsDescendantOf(d, BtnEraser))
        {
            PopupFlyAnimator.FlyOut(EraserPalette, EraserPaletteRoot);
        }
    }

    /// <summary>视觉/逻辑树向上查找祖先（Popup 子树用视觉树，与主树隔离）。</summary>
    private static bool IsDescendantOf(DependencyObject? node, DependencyObject ancestor)
    {
        while (node != null)
        {
            if (ReferenceEquals(node, ancestor))
                return true;
            node = node is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    /// <summary>面板滑入动画（纯滑入：整块从下方滑入，150ms CircleEase EaseOut 由快到慢，无淡入）。
    /// 由 PenPalette.Opened 经 Dispatcher（Loaded 优先级）调用：Popup 子树就绪后动画才启动，首开播放完整。
    /// 动画统一实现在 PopupFlyAnimator（初态已在打开前预设，此处幂等重设）。</summary>
    private void FlyInPalette()
        => PopupFlyAnimator.FlyIn(PenPalette, PenPaletteRoot, PaletteBelow);

    /// <summary>面积擦（EraserShape 由 MainWindow 在切橡皮瞬间统一设置，保证黑板擦指针首显）。
    /// 交互对齐批注按钮：未激活→只切橡皮（不弹菜单）；已激活→切换橡皮选项 Popup。</summary>
    private void EraserIcon_Click(object sender, RoutedEventArgs e)
    {
        if (Vm?.InkTool.ActiveTool != InkToolMode.Eraser)
        {
            Vm?.InkTool.SetActiveTool(InkToolMode.Eraser);
            UpdateBoardToolState("eraser");
        }
        else if (EraserPalette.IsOpen && !PopupFlyAnimator.IsClosing(EraserPalette))
        {
            PopupFlyAnimator.FlyOut(EraserPalette, EraserPaletteRoot);
        }
        else
        {
            // 滑出动画进行中再点按钮：中止滑出立即关闭后重开（避免 150ms 内点击无反应的死点）
            if (PopupFlyAnimator.IsClosing(EraserPalette))
                PopupFlyAnimator.AbortFlyOut(EraserPalette);
            // 互斥：打开橡皮菜单时关掉墨迹菜单（避免双菜单叠加）
            if (PenPalette.IsOpen)
                PopupFlyAnimator.FlyOut(PenPalette, PenPaletteRoot);
            // 面板跟随浮动栏缩放档（Popup 不在 Viewbox 内，需自行应用），再乘 0.65 让菜单小一号
            double s = ViewboxFloatingBarScaleTransform.ScaleX * 0.65;
            EraserPaletteRoot.LayoutTransform = new ScaleTransform(s, s);
            EraserPalette.PlacementTarget = BtnEraser;
            // 打开前回填 UI：Pivot 页签、粗细滑块（值=SliderFromEraserSize(EraserSize)）、灵敏度条、手掌擦除/笔尖模式开关、滑动清空滑块复位
            if (Vm is { } vm)
            {
                _syncingEraserMenu = true;
                PivotEraser.SelectedIndex = Math.Clamp(vm.InkTool.EraserMode, 0, 2);
                double eraserSlider = InkToolViewModel.SliderFromEraserSize(vm.InkTool.EraserSize);
                EraserSizeSlider.Value = eraserSlider;
                SmartEraserSizeSlider.Value = eraserSlider;
                EraserSensitivityStrip.SelectedIndex = Math.Clamp(vm.Settings.EraserSensitivitySetting, 0, 2);
                _syncingEraserMenu = false;
                _syncingEraserToggles = true;
                ToggleSwitchPalmEraseSmart.IsOn = ToggleSwitchPalmEraseArea.IsOn = ToggleSwitchPalmEraseStroke.IsOn = vm.Settings.IsPalmEraseEnabled;
                ToggleSwitchNibModeSmart.IsOn = ToggleSwitchNibModeArea.IsOn = ToggleSwitchNibModeStroke.IsOn = vm.Settings.IsNibModeEnabled;
                ToggleSwitchNibModeSmart.IsEnabled = ToggleSwitchNibModeArea.IsEnabled = ToggleSwitchNibModeStroke.IsEnabled = vm.Settings.IsPalmEraseEnabled;
                _syncingEraserToggles = false;
            }
            ResetClearInkSlider();
            // 打开前预设动画初态（纯滑入：整块位于终点下方，150ms EaseOut 由快到慢滑入）
            PopupFlyAnimator.EnsureMeasured(EraserPaletteRoot);   // 首开 ActualHeight=0：先同步布局取真实高度
            EraserPaletteRoot.RenderTransform = new TranslateTransform(0, PaletteInitialOffset(EraserPaletteRoot.ActualHeight));
            EraserPaletteRoot.RenderTransformOrigin = new Point(0.5, 1);
            EraserPalette.IsOpen = true;   // FlyIn 由 Opened 事件经 Dispatcher 启动（见构造器）
            HookOutsideClose();            // 点外关闭（橡皮按钮自身豁免，toggle 不受影响）
        }
    }

    /// <summary>橡皮菜单滑入动画（同 FlyInPalette：由 Opened 经 Dispatcher（Loaded 优先级）调用，首开播放完整）。</summary>
    private void FlyInEraserPalette()
        => PopupFlyAnimator.FlyIn(EraserPalette, EraserPaletteRoot, PaletteBelow);

    /// <summary>Pivot 页签切换 → 智能擦/面积擦/墨迹擦（0/1/2；IsStrokeEraser 驱动 EditingMode 通知页面画布），并持久化设置。
    /// 顺序照画板 EraserIconByStrokes_Click：先设 EraserShape 再写模式——PDF 侧模式经绑定传播
    /// （订阅早于 MainWindow 刷新），必须在写 VM 之前把形状设好；同帧"形状→模式"触发 WPF 光标失效重建，
    /// 面积擦大矩形点擦光标不再在墨迹擦模式残留成大白方块。前端阶段智能擦与面积擦共用面积擦路径。</summary>
    private void PivotEraser_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingEraserMenu) return;
        if (Vm is { } vm)
        {
            int mode = Math.Clamp(PivotEraser.SelectedIndex, 0, 2);
            bool byStroke = mode == 2;
            if (Window.GetWindow(this) is MainWindow mainWindow)
                mainWindow.ApplyEraserShapeForMode(byStroke);
            vm.InkTool.EraserMode = mode;
            if (vm.Settings.EraserModeSetting != mode)
            {
                vm.Settings.EraserModeSetting = mode;
                SettingsService.Save(vm.Settings);
            }
        }
    }

    /// <summary>橡皮菜单回填/两粗细滑块互同步的重入守卫。</summary>
    private bool _syncingEraserMenu;

    /// <summary>橡皮粗细滑块（1-30；智能擦/面积擦两页签共用）→ 实际 EraserSize=15+3.5x（MainWindow 监听变更统一刷 EraserShape），
    /// 并回写 EraserSizeSetting 持久化（同值守卫：菜单打开回填滑块不重复存盘）。</summary>
    private void EraserSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingEraserMenu) return;
        if (Vm is not { } vm) return;
        vm.InkTool.EraserSize = InkToolViewModel.EraserSizeFromSlider(e.NewValue);
        _syncingEraserMenu = true;
        EraserSizeSlider.Value = e.NewValue;
        SmartEraserSizeSlider.Value = e.NewValue;
        _syncingEraserMenu = false;
        if (vm.Settings.EraserSizeSetting != (int)e.NewValue)
        {
            vm.Settings.EraserSizeSetting = (int)e.NewValue;
            SettingsService.Save(vm.Settings);
        }
    }

    /// <summary>智能擦灵敏度条（低/中/高）：写 EraserSensitivitySetting 并保存。</summary>
    private void EraserSensitivityStrip_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingEraserMenu) return;
        if (Vm is not { } vm) return;
        int sensitivity = Math.Clamp(EraserSensitivityStrip.SelectedIndex, 0, 2);
        if (vm.Settings.EraserSensitivitySetting != sensitivity)
        {
            vm.Settings.EraserSensitivitySetting = sensitivity;
            SettingsService.Save(vm.Settings);
        }
    }

    // ────────── 手掌擦除 / 笔尖模式（橡皮菜单两页签各一份开关，靠同一处理器 + 重入守卫互同步）──────────

    /// <summary>回填/互同步重入守卫（菜单打开回填与页签互同步时不写回设置）。</summary>
    private bool _syncingEraserToggles;

    /// <summary>手掌擦除开关（面积擦/墨迹擦两页签共享）：写设置 → 持久化 → 互同步两开关 →
    /// 联动笔尖模式开关的可操作性（手掌擦除关则笔尖模式不可点；值不清零，重开后恢复原选择）。</summary>
    private void ToggleSwitchPalmErase_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingEraserToggles) return;
        if (sender is not iNKORE.UI.WPF.Modern.Controls.ToggleSwitch ts || Vm is not { } vm) return;

        if (vm.Settings.IsPalmEraseEnabled != ts.IsOn)
        {
            vm.Settings.IsPalmEraseEnabled = ts.IsOn;
            SettingsService.Save(vm.Settings);
        }

        _syncingEraserToggles = true;
        if (ToggleSwitchPalmEraseSmart is { } psm) psm.IsOn = ts.IsOn;
        if (ToggleSwitchPalmEraseArea is { } pa) pa.IsOn = ts.IsOn;
        if (ToggleSwitchPalmEraseStroke is { } ps) ps.IsOn = ts.IsOn;
        if (ToggleSwitchNibModeSmart is { } nsm) nsm.IsEnabled = ts.IsOn;
        if (ToggleSwitchNibModeArea is { } na) na.IsEnabled = ts.IsOn;
        if (ToggleSwitchNibModeStroke is { } ns) ns.IsEnabled = ts.IsOn;
        _syncingEraserToggles = false;
    }

    /// <summary>笔尖模式开关（面积擦/墨迹擦两页签共享）：写设置 → 持久化 → 互同步两开关。
    /// 只改手掌识别阈值（笔尖档/手指档），手掌擦除关闭时该开关被禁用、不会走到这里。</summary>
    private void ToggleSwitchNibMode_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingEraserToggles) return;
        if (sender is not iNKORE.UI.WPF.Modern.Controls.ToggleSwitch ts || Vm is not { } vm) return;

        if (vm.Settings.IsNibModeEnabled != ts.IsOn)
        {
            vm.Settings.IsNibModeEnabled = ts.IsOn;
            SettingsService.Save(vm.Settings);
        }

        _syncingEraserToggles = true;
        if (ToggleSwitchNibModeSmart is { } nsm) nsm.IsOn = ts.IsOn;
        if (ToggleSwitchNibModeArea is { } na) na.IsOn = ts.IsOn;
        if (ToggleSwitchNibModeStroke is { } ns) ns.IsOn = ts.IsOn;
        _syncingEraserToggles = false;
    }

    // ────────── 滑动清空滑块（确认样式：拖到底松手清空当前页后直接回左，无已清空特效/红底）──────────

    /// <summary>滑块行程：(轨道160 - 边框2) 内部158 - 滑块40 - 左右内边距各4 = 110（抵到右端时右侧间隙与左侧 4px 相等）。</summary>
    private const double ClearInkMaxX = 110;

    private double _clearInkX;                                   // 当前位移
    private readonly TranslateTransform _clearInkTransform = new();   // 拖动/回弹统一作用的变换

    private void ClearInkThumb_DragStarted(object sender, DragStartedEventArgs e)
    {
        // 回弹动画中途抓取：DP 读回动画当前值 → 摘动画 → 基值对齐（避免跳变）
        _clearInkX = Math.Clamp(_clearInkTransform.X, 0, ClearInkMaxX);
        ClearInkThumb.BeginAnimation(TranslateTransform.XProperty, null);
        _clearInkTransform.X = _clearInkX;
    }

    private void ClearInkThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        _clearInkX = Math.Clamp(_clearInkX + e.HorizontalChange, 0, ClearInkMaxX);
        _clearInkTransform.X = _clearInkX;
        // 文字：滑块一动即快速淡出（12px 内隐没）
        ClearInkLabel.Opacity = Math.Max(0, 1 - _clearInkX / 12);
    }

    private void ClearInkThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (_clearInkX >= ClearInkMaxX * 0.95)
            CompleteClearInk();
        else
            AnimateClearInkBack();
    }

    /// <summary>键盘可达：方向键步进（行程/10）、Home 归零、End 直达即清空。</summary>
    private void ClearInkThumb_KeyDown(object sender, KeyEventArgs e)
    {
        double step = ClearInkMaxX / 10;
        switch (e.Key)
        {
            case Key.Right:
            case Key.Up:
                _clearInkX = Math.Min(ClearInkMaxX, _clearInkX + step);
                break;
            case Key.Left:
            case Key.Down:
                _clearInkX = Math.Max(0, _clearInkX - step);
                break;
            case Key.Home:
                _clearInkX = 0;
                break;
            case Key.End:
                _clearInkX = ClearInkMaxX;
                break;
            default:
                return;
        }
        e.Handled = true;
        ClearInkThumb.BeginAnimation(TranslateTransform.XProperty, null);
        _clearInkTransform.X = _clearInkX;
        ClearInkLabel.Opacity = Math.Max(0, 1 - _clearInkX / 12);
        if (_clearInkX >= ClearInkMaxX)
            CompleteClearInk();
    }

    /// <summary>滑到底：清空当前显示页墨迹（MainWindow 统一入口，绕面积擦累加器并登记可撤销历史），随即回左。
    /// 仅在成功清空时按设置自动切换编辑模式并关闭橡皮菜单（未成功：滑块回弹、菜单保持打开）。</summary>
    private void CompleteClearInk()
    {
        bool cleared = false;
        if (Window.GetWindow(this) is MainWindow mainWindow)
            cleared = mainWindow.ClearCurrentPageInk();
        AnimateClearInkBack();
        if (!cleared || Vm is not { } vm) return;

        switch (vm.Settings.ClearInkAutoSwitchMode)
        {
            case 1:   // 切换到鼠标
                CursorIcon_Click(null!, null!);
                break;
            case 2:   // 切换到墨迹（清空时 ActiveTool=Eraser，必走切模式分支，不会误开墨迹菜单）
                PenIcon_Click(null!, null!);
                break;
            case 3:   // 切换到选择
                SelectIcon_Click(null!, null!);
                break;
            // case 0 = 保持在橡皮：不切
        }
        PopupFlyAnimator.FlyOut(EraserPalette, EraserPaletteRoot);   // 成功清空即关橡皮菜单（滑出动画，幂等）
    }

    /// <summary>回弹到初始位：文字立即复原，滑块 160ms EaseOut 滑回（无淡入）。</summary>
    private void AnimateClearInkBack()
    {
        double from = _clearInkX;
        _clearInkX = 0;
        ClearInkLabel.Opacity = 1;
        if (from <= 0)
        {
            _clearInkTransform.X = 0;
            return;
        }
        ClearInkThumb.BeginAnimation(TranslateTransform.XProperty, null);
        _clearInkTransform.X = 0;   // 基值归零：动画结束后回落正确
        var anim = new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        anim.Completed += (_, _) => ClearInkThumb.BeginAnimation(TranslateTransform.XProperty, null);
        ClearInkThumb.BeginAnimation(TranslateTransform.XProperty, anim);
    }

    /// <summary>打开菜单前复位滑块（拖动中途关菜单的兜底）。</summary>
    private void ResetClearInkSlider()
    {
        _clearInkX = 0;
        ClearInkThumb.BeginAnimation(TranslateTransform.XProperty, null);
        _clearInkTransform.X = 0;
        ClearInkLabel.Opacity = 1;
    }

    /// <summary>选择（ICA 屏幕浮动栏 SymbolIconSelect_Click 语义：切入 InkCanvas 内建套索选择模式）；
    /// 已是选择模式后再次点击 = 全选/取消全选本页墨迹（ICA BtnSelect_Click 语义，对齐画板侧）。</summary>
    private void SelectIcon_Click(object sender, RoutedEventArgs e)
    {
        if (Vm?.InkTool.ActiveTool == InkToolMode.Select)
        {
            if (Window.GetWindow(this) is MainWindow mainWindow)
                mainWindow.ToggleSelectAllCurrentPageInk();
            return;
        }
        Vm?.InkTool.SetActiveTool(InkToolMode.Select);
        UpdateBoardToolState("select");
    }

    // ────────── 色板上色（固定 11 色 + 光谱自定义圆）──────────

    /// <summary>三页色块按固定色表上色；勾图按色块亮度选黑/白；光谱圆中心显示当前自定义色。</summary>
    private void ApplyPaletteColors()
    {
        if (Vm is not { } vm)
            return;
        var sets = new (int Key, Border Hard, Border Soft, Border Hl, Border Laser,
            Viewbox HardBox, Viewbox SoftBox, Viewbox HlBox, Viewbox LaserBox)[]
        {
            (0, BorderPenColorBlackHard, BorderPenColorBlackSoft, BorderPenColorBlackHighlighter, BorderPenColorBlackLaser,
                ViewboxBtnColorBlackHardContent, ViewboxBtnColorBlackSoftContent, ViewboxBtnColorBlackHighlighterContent, ViewboxBtnColorBlackLaserContent),
            (5, BorderPenColorWhiteHard, BorderPenColorWhiteSoft, BorderPenColorWhiteHighlighter, BorderPenColorWhiteLaser,
                ViewboxBtnColorWhiteHardContent, ViewboxBtnColorWhiteSoftContent, ViewboxBtnColorWhiteHighlighterContent, ViewboxBtnColorWhiteLaserContent),
            (6, BorderPenColorPinkHard, BorderPenColorPinkSoft, BorderPenColorPinkHighlighter, BorderPenColorPinkLaser,
                ViewboxBtnColorPinkHardContent, ViewboxBtnColorPinkSoftContent, ViewboxBtnColorPinkHighlighterContent, ViewboxBtnColorPinkLaserContent),
            (1, BorderPenColorRedHard, BorderPenColorRedSoft, BorderPenColorRedHighlighter, BorderPenColorRedLaser,
                ViewboxBtnColorRedHardContent, ViewboxBtnColorRedSoftContent, ViewboxBtnColorRedHighlighterContent, ViewboxBtnColorRedLaserContent),
            (8, BorderPenColorOrangeHard, BorderPenColorOrangeSoft, BorderPenColorOrangeHighlighter, BorderPenColorOrangeLaser,
                ViewboxBtnColorOrangeHardContent, ViewboxBtnColorOrangeSoftContent, ViewboxBtnColorOrangeHighlighterContent, ViewboxBtnColorOrangeLaserContent),
            (4, BorderPenColorYellowHard, BorderPenColorYellowSoft, BorderPenColorYellowHighlighter, BorderPenColorYellowLaser,
                ViewboxBtnColorYellowHardContent, ViewboxBtnColorYellowSoftContent, ViewboxBtnColorYellowHighlighterContent, ViewboxBtnColorYellowLaserContent),
            (11, BorderPenColorLightGreenHard, BorderPenColorLightGreenSoft, BorderPenColorLightGreenHighlighter, BorderPenColorLightGreenLaser,
                ViewboxBtnColorLightGreenHardContent, ViewboxBtnColorLightGreenSoftContent, ViewboxBtnColorLightGreenHighlighterContent, ViewboxBtnColorLightGreenLaserContent),
            (2, BorderPenColorGreenHard, BorderPenColorGreenSoft, BorderPenColorGreenHighlighter, BorderPenColorGreenLaser,
                ViewboxBtnColorGreenHardContent, ViewboxBtnColorGreenSoftContent, ViewboxBtnColorGreenHighlighterContent, ViewboxBtnColorGreenLaserContent),
            (3, BorderPenColorBlueHard, BorderPenColorBlueSoft, BorderPenColorBlueHighlighter, BorderPenColorBlueLaser,
                ViewboxBtnColorBlueHardContent, ViewboxBtnColorBlueSoftContent, ViewboxBtnColorBlueHighlighterContent, ViewboxBtnColorBlueLaserContent),
            (9, BorderPenColorDeepBlueHard, BorderPenColorDeepBlueSoft, BorderPenColorDeepBlueHighlighter, BorderPenColorDeepBlueLaser,
                ViewboxBtnColorDeepBlueHardContent, ViewboxBtnColorDeepBlueSoftContent, ViewboxBtnColorDeepBlueHighlighterContent, ViewboxBtnColorDeepBlueLaserContent),
            (10, BorderPenColorPurpleHard, BorderPenColorPurpleSoft, BorderPenColorPurpleHighlighter, BorderPenColorPurpleLaser,
                ViewboxBtnColorPurpleHardContent, ViewboxBtnColorPurpleSoftContent, ViewboxBtnColorPurpleHighlighterContent, ViewboxBtnColorPurpleLaserContent),
        };
        foreach (var s in sets)
        {
            if (!InkToolViewModel.PenColorMap.TryGetValue(s.Key, out var color))
                continue;
            var brush = new SolidColorBrush(color);
            s.Hard.Background = brush;
            s.Soft.Background = brush;
            s.Hl.Background = brush;
            s.Laser.Background = brush;
            bool blackCheck = IsLightColor(color);
            SetCheckSource(s.HardBox, blackCheck);
            SetCheckSource(s.SoftBox, blackCheck);
            SetCheckSource(s.HlBox, blackCheck);
            SetCheckSource(s.LaserBox, blackCheck);
        }
        UpdateCustomColorCenters();
        UpdateInkColorCheckmarks(vm.InkTool.InkColor);
        _colorWheelBrush ??= CreateColorWheelBrush(96);
        BorderPenColorCustomHard.Background = _colorWheelBrush;
        BorderPenColorCustomSoft.Background = _colorWheelBrush;
        BorderPenColorCustomHighlighter.Background = _colorWheelBrush;
        BorderPenColorCustomLaser.Background = _colorWheelBrush;
    }

    private static ImageBrush? _colorWheelBrush;

    /// <summary>生成 HSV 真色轮画刷（圆心顶部起红色、顺时针色相环，圆外透明），缓存复用。</summary>
    private static ImageBrush CreateColorWheelBrush(int size)
    {
        var bitmap = new WriteableBitmap(size, size, 96, 96, PixelFormats.Bgra32, null);
        var pixels = new byte[size * size * 4];
        double c = (size - 1) / 2.0;
        double radius = size / 2.0;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                double dx = x - c, dy = y - c;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                int offset = (y * size + x) * 4;
                if (dist > radius)
                {
                    pixels[offset + 3] = 0;
                    continue;
                }
                double hue = (Math.Atan2(dy, dx) * 180.0 / Math.PI + 90.0 + 360.0) % 360.0;
                double h = hue / 60.0;
                int sector = (int)h % 6;
                double f = h - Math.Floor(h);
                double r = 1, g = 1, b = 1;
                switch (sector)
                {
                    case 0: g = f; b = 0; break;
                    case 1: r = 1 - f; g = 1; b = 0; break;
                    case 2: r = 0; g = 1; b = f; break;
                    case 3: r = 0; g = 1 - f; b = 1; break;
                    case 4: r = f; g = 0; b = 1; break;
                    default: r = 1; g = 0; b = 1 - f; break;
                }
                byte alpha = (byte)(Math.Clamp(radius - dist + 0.5, 0, 1) * 255);
                pixels[offset] = (byte)(b * 255);
                pixels[offset + 1] = (byte)(g * 255);
                pixels[offset + 2] = (byte)(r * 255);
                pixels[offset + 3] = alpha;
            }
        }
        bitmap.WritePixels(new Int32Rect(0, 0, size, size), pixels, size * 4, 0);
        bitmap.Freeze();
        var brush = new ImageBrush(bitmap) { Stretch = Stretch.Uniform };
        brush.Freeze();
        return brush;
    }

    /// <summary>色块亮度判定（白/黄/浅绿等浅色块用黑色勾，其余用白色勾）。</summary>
    private static bool IsLightColor(Color c)
        => 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B > 150;

    /// <summary>设置色块勾图的黑/白版本。</summary>
    private static void SetCheckSource(Viewbox box, bool black)
    {
        if (box.Child is Image img)
            img.Source = new BitmapImage(new Uri(black
                ? "pack://application:,,,/Resources/Icons-png/checked-black.png"
                : "pack://application:,,,/Resources/Icons-png/checked-white.png"));
    }

    /// <summary>光谱圆中心小圆显示当前自定义色（勾图按自定义色亮度选黑/白）。</summary>
    private void UpdateCustomColorCenters()
    {
        if (Vm is not { } vm)
            return;
        var color = vm.InkTool.CustomPenColor;
        var brush = new SolidColorBrush(color);
        BorderPenColorCustomCenterHard.Background = brush;
        BorderPenColorCustomCenterSoft.Background = brush;
        BorderPenColorCustomCenterHighlighter.Background = brush;
        BorderPenColorCustomCenterLaser.Background = brush;
        bool blackCheck = IsLightColor(color);
        SetCheckSource(ViewboxBtnColorCustomHardContent, blackCheck);
        SetCheckSource(ViewboxBtnColorCustomSoftContent, blackCheck);
        SetCheckSource(ViewboxBtnColorCustomHighlighterContent, blackCheck);
        SetCheckSource(ViewboxBtnColorCustomLaserContent, blackCheck);
    }

    // ────────── 颜色选择（色块用 MouseUp，三个页签共用同一色号）──────────

    private void BtnColorBlack_Click(object sender, MouseButtonEventArgs e) => SetInkColor(0);
    private void BtnColorWhite_Click(object sender, MouseButtonEventArgs e) => SetInkColor(5);
    private void BtnColorPink_Click(object sender, MouseButtonEventArgs e) => SetInkColor(6);
    private void BtnColorRed_Click(object sender, MouseButtonEventArgs e) => SetInkColor(1);
    private void BtnColorOrange_Click(object sender, MouseButtonEventArgs e) => SetInkColor(8);
    private void BtnColorYellow_Click(object sender, MouseButtonEventArgs e) => SetInkColor(4);
    private void BtnColorLightGreen_Click(object sender, MouseButtonEventArgs e) => SetInkColor(11);
    private void BtnColorGreen_Click(object sender, MouseButtonEventArgs e) => SetInkColor(2);
    private void BtnColorBlue_Click(object sender, MouseButtonEventArgs e) => SetInkColor(3);
    private void BtnColorDeepBlue_Click(object sender, MouseButtonEventArgs e) => SetInkColor(9);
    private void BtnColorPurple_Click(object sender, MouseButtonEventArgs e) => SetInkColor(10);

    /// <summary>设置墨迹颜色：切到批注模式 + 更新选中勾标 + 关闭墨迹菜单（点任意色块即关）。</summary>
    private void SetInkColor(int inkColor)
    {
        Vm?.InkTool.SetInkColor(inkColor);
        UpdateInkColorCheckmarks(inkColor);
        RefreshInkPreview();
        Vm?.InkTool.SetActiveTool(InkToolMode.Pen);
        UpdateBoardToolState("color");
        PopupFlyAnimator.FlyOut(PenPalette, PenPaletteRoot);
        SaveInkOptions();
    }

    /// <summary>选中色显示勾标（checked-*.png），其余隐藏；三个页签同刷，自定义色额外显示中心圆。</summary>
    private void UpdateInkColorCheckmarks(int inkColor)
    {
        var sets = new (int Key, Viewbox Hard, Viewbox Soft, Viewbox Hl, Viewbox Laser,
            Border HardCenter, Border SoftCenter, Border HlCenter, Border LaserCenter)[]
        {
            (0, ViewboxBtnColorBlackHardContent, ViewboxBtnColorBlackSoftContent, ViewboxBtnColorBlackHighlighterContent, ViewboxBtnColorBlackLaserContent,
                BorderPenColorCustomCenterHard, BorderPenColorCustomCenterSoft, BorderPenColorCustomCenterHighlighter, BorderPenColorCustomCenterLaser),
            (5, ViewboxBtnColorWhiteHardContent, ViewboxBtnColorWhiteSoftContent, ViewboxBtnColorWhiteHighlighterContent, ViewboxBtnColorWhiteLaserContent,
                BorderPenColorCustomCenterHard, BorderPenColorCustomCenterSoft, BorderPenColorCustomCenterHighlighter, BorderPenColorCustomCenterLaser),
            (6, ViewboxBtnColorPinkHardContent, ViewboxBtnColorPinkSoftContent, ViewboxBtnColorPinkHighlighterContent, ViewboxBtnColorPinkLaserContent,
                BorderPenColorCustomCenterHard, BorderPenColorCustomCenterSoft, BorderPenColorCustomCenterHighlighter, BorderPenColorCustomCenterLaser),
            (1, ViewboxBtnColorRedHardContent, ViewboxBtnColorRedSoftContent, ViewboxBtnColorRedHighlighterContent, ViewboxBtnColorRedLaserContent,
                BorderPenColorCustomCenterHard, BorderPenColorCustomCenterSoft, BorderPenColorCustomCenterHighlighter, BorderPenColorCustomCenterLaser),
            (8, ViewboxBtnColorOrangeHardContent, ViewboxBtnColorOrangeSoftContent, ViewboxBtnColorOrangeHighlighterContent, ViewboxBtnColorOrangeLaserContent,
                BorderPenColorCustomCenterHard, BorderPenColorCustomCenterSoft, BorderPenColorCustomCenterHighlighter, BorderPenColorCustomCenterLaser),
            (4, ViewboxBtnColorYellowHardContent, ViewboxBtnColorYellowSoftContent, ViewboxBtnColorYellowHighlighterContent, ViewboxBtnColorYellowLaserContent,
                BorderPenColorCustomCenterHard, BorderPenColorCustomCenterSoft, BorderPenColorCustomCenterHighlighter, BorderPenColorCustomCenterLaser),
            (11, ViewboxBtnColorLightGreenHardContent, ViewboxBtnColorLightGreenSoftContent, ViewboxBtnColorLightGreenHighlighterContent, ViewboxBtnColorLightGreenLaserContent,
                BorderPenColorCustomCenterHard, BorderPenColorCustomCenterSoft, BorderPenColorCustomCenterHighlighter, BorderPenColorCustomCenterLaser),
            (2, ViewboxBtnColorGreenHardContent, ViewboxBtnColorGreenSoftContent, ViewboxBtnColorGreenHighlighterContent, ViewboxBtnColorGreenLaserContent,
                BorderPenColorCustomCenterHard, BorderPenColorCustomCenterSoft, BorderPenColorCustomCenterHighlighter, BorderPenColorCustomCenterLaser),
            (3, ViewboxBtnColorBlueHardContent, ViewboxBtnColorBlueSoftContent, ViewboxBtnColorBlueHighlighterContent, ViewboxBtnColorBlueLaserContent,
                BorderPenColorCustomCenterHard, BorderPenColorCustomCenterSoft, BorderPenColorCustomCenterHighlighter, BorderPenColorCustomCenterLaser),
            (9, ViewboxBtnColorDeepBlueHardContent, ViewboxBtnColorDeepBlueSoftContent, ViewboxBtnColorDeepBlueHighlighterContent, ViewboxBtnColorDeepBlueLaserContent,
                BorderPenColorCustomCenterHard, BorderPenColorCustomCenterSoft, BorderPenColorCustomCenterHighlighter, BorderPenColorCustomCenterLaser),
            (10, ViewboxBtnColorPurpleHardContent, ViewboxBtnColorPurpleSoftContent, ViewboxBtnColorPurpleHighlighterContent, ViewboxBtnColorPurpleLaserContent,
                BorderPenColorCustomCenterHard, BorderPenColorCustomCenterSoft, BorderPenColorCustomCenterHighlighter, BorderPenColorCustomCenterLaser),
            (InkToolViewModel.CustomColorIndex, ViewboxBtnColorCustomHardContent, ViewboxBtnColorCustomSoftContent, ViewboxBtnColorCustomHighlighterContent, ViewboxBtnColorCustomLaserContent,
                BorderPenColorCustomCenterHard, BorderPenColorCustomCenterSoft, BorderPenColorCustomCenterHighlighter, BorderPenColorCustomCenterLaser),
        };
        foreach (var s in sets)
        {
            bool selected = s.Key == inkColor;
            var vis = selected ? Visibility.Visible : Visibility.Collapsed;
            s.Hard.Visibility = vis;
            s.Soft.Visibility = vis;
            s.Hl.Visibility = vis;
            s.Laser.Visibility = vis;
            if (s.Key == InkToolViewModel.CustomColorIndex)
            {
                s.HardCenter.Visibility = vis;
                s.SoftCenter.Visibility = vis;
                s.HlCenter.Visibility = vis;
                s.LaserCenter.Visibility = vis;
            }
        }
    }

    // ────────── 笔锋/多指书写/滑块 ──────────

    private void InkWidthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Vm != null)
            Vm.InkTool.InkWidth = e.NewValue;
        UpdateWidthDots();
        RefreshInkPreview();
        SaveInkOptions();
    }

    private void InkAlphaSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Vm != null)
            Vm.InkTool.InkAlpha = (byte)e.NewValue;
        RefreshInkPreview();
        SaveInkOptions();
    }

    private void InkHighlighterWidthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Vm != null)
            Vm.InkTool.InkWidth = e.NewValue;   // 荧光笔页签激活时 InkWidth 即荧光笔粗细（按类型记忆由 VM 处理）
        UpdateWidthDots();
        RefreshInkPreview();
        SaveInkOptions();
    }

    // ────────── 粗细档位点（3 / 7 / 10 / 15 / 25）──────────

    private static readonly double[] WidthSteps = { 3, 7, 10, 15, 25 };

    /// <summary>点选档位：设置当前页签对应滑块值（复用 ValueChanged 写 VM / 保存 / 预览）。</summary>
    private void InkWidthDot_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string tag || !double.TryParse(tag, out double width))
            return;
        switch (PivotInk.SelectedIndex)
        {
            case 0: InkWidthSliderHard.Value = width; break;
            case 1: InkWidthSliderSoft.Value = width; break;
            case 2: InkHighlighterWidthSlider.Value = width; break;
            case 3: InkWidthSliderLaser.Value = width; break;
        }
    }

    /// <summary>滑块值命中档位时给对应点套强调色圆环，否则全部透明（非档位值不选中任何点）。</summary>
    private void UpdateWidthDots()
    {
        if (!_paletteReady)
            return;
        Border[] dots = PivotInk.SelectedIndex switch
        {
            0 => new[] { WidthDot3Hard, WidthDot7Hard, WidthDot10Hard, WidthDot15Hard, WidthDot25Hard },
            1 => new[] { WidthDot3Soft, WidthDot7Soft, WidthDot10Soft, WidthDot15Soft, WidthDot25Soft },
            2 => new[] { WidthDot3Highlighter, WidthDot7Highlighter, WidthDot10Highlighter, WidthDot15Highlighter, WidthDot25Highlighter },
            _ => new[] { WidthDot3Laser, WidthDot7Laser, WidthDot10Laser, WidthDot15Laser, WidthDot25Laser }
        };
        double value = PivotInk.SelectedIndex switch
        {
            0 => InkWidthSliderHard.Value,
            1 => InkWidthSliderSoft.Value,
            2 => InkHighlighterWidthSlider.Value,
            _ => InkWidthSliderLaser.Value
        };
        var accent = new SolidColorBrush((Color)ColorConverter.ConvertFromString(Vm?.Settings.AccentColor ?? "#005FB0"));
        for (int i = 0; i < dots.Length; i++)
            dots[i].BorderBrush = Math.Abs(value - WidthSteps[i]) < 0.01 ? accent : Brushes.Transparent;
    }

    // ────────── 墨迹预览（真实 InkCanvas 双波笔迹）──────────

    /// <summary>按当前活动页签重绘预览笔迹（颜色/粗细/荧光笔不透明度跟随 VM）。</summary>
    private void RefreshInkPreview()
    {
        if (!_paletteReady || Vm is not { } vm)
            return;
        var wave = BuildWavePoints();
        var da = CreatePreviewAttributes(vm.InkTool);
        PreviewInkHard.Strokes.Clear();
        PreviewInkSoft.Strokes.Clear();
        PreviewInkHighlighter.Strokes.Clear();
        PreviewInkLaser.Strokes.Clear();
        var canvas = PivotInk.SelectedIndex switch
        {
            0 => PreviewInkHard,
            1 => PreviewInkSoft,
            2 => PreviewInkHighlighter,
            _ => PreviewInkLaser
        };
        if (PivotInk.SelectedIndex == 3)
        {
            // 激光笔预览：先叠一条居中光晕（同笔色半透明、宽度随粗细放大），再画主笔迹
            var sc = vm.InkTool.CurrentInkColor;
            var glowDa = da.Clone();
            glowDa.Color = Color.FromArgb(85, sc.R, sc.G, sc.B);
            glowDa.Width = glowDa.Height = da.Width * 1.8 + 2;
            UpdatePreviewCanvas(canvas, wave, glowDa);
        }
        UpdatePreviewCanvas(canvas, wave, da);
        if (PivotInk.SelectedIndex == 3)
        {
            // 激光笔预览：主笔后居中叠加白色内芯（宽 = 主笔宽×0.5）→ 整条墨迹边缘为选中色、中间为白色
            var coreDa = da.Clone();
            coreDa.Color = Color.FromArgb(255, 255, 255, 255);
            coreDa.Width = coreDa.Height = da.Width * 0.5;
            UpdatePreviewCanvas(canvas, wave, coreDa);
        }
    }

    /// <summary>预览波形采样（300×60 坐标系，一上一下，左右端微差）。</summary>
    private static Point[] BuildWavePoints()
    {
        Point p0 = new(10, 36), c1 = new(50, 6), c2 = new(90, 0), p1 = new(150, 30),
              c3 = new(210, 60), c4 = new(250, 58), p2 = new(290, 24);
        var pts = new List<Point>(62);
        for (int i = 0; i <= 30; i++)
            pts.Add(CubicPoint(p0, c1, c2, p1, i / 30.0));
        for (int i = 1; i <= 30; i++)
            pts.Add(CubicPoint(p1, c3, c4, p2, i / 30.0));
        return pts.ToArray();
    }

    private static Point CubicPoint(Point a, Point b, Point c, Point d, double t)
    {
        double u = 1 - t;
        double x = u * u * u * a.X + 3 * u * u * t * b.X + 3 * u * t * t * c.X + t * t * t * d.X;
        double y = u * u * u * a.Y + 3 * u * u * t * b.Y + 3 * u * t * t * c.Y + t * t * t * d.Y;
        return new Point(x, y);
    }

    /// <summary>预览笔迹属性（与实际书写笔尖同源：毛笔斜椭圆/圆点，荧光笔竖矩形/椭圆，静态笔迹忽略压感）。</summary>
    private static DrawingAttributes CreatePreviewAttributes(InkToolViewModel t)
    {
        var da = new DrawingAttributes { FitToCurve = true, IgnorePressure = true, StylusTip = StylusTip.Ellipse };
        if (t.InkType == InkPenType.Laser)
        {
            // 激光笔：恒定宽度、圆头、粗细不除二（预览不缩放，宽度直接取滑块值）
            da.Color = t.CurrentInkColor;
            da.IsHighlighter = false;
            da.StylusTip = StylusTip.Ellipse;
            da.StylusTipTransform = Matrix.Identity;
            da.Width = t.InkWidth;
            da.Height = t.InkWidth;
            return da;
        }
        if (t.InkType == InkPenType.Highlighter)
        {
            var c = t.CurrentInkColor;
            da.Color = Color.FromArgb(t.InkAlpha, c.R, c.G, c.B);
            da.IsHighlighter = true;
            da.StylusTipTransform = Matrix.Identity;
            da.Height = Math.Min(30 + t.InkWidth * 2, 30);
            if (t.HighlighterInkStyleEnabled)
            {
                da.StylusTip = StylusTip.Rectangle;
                da.Width = da.Height / 8;   // 1:8 竖直矩形（对齐 UInk nib aspect 0.125）
            }
            else
            {
                da.Width = da.Height;
            }
        }
        else
        {
            da.Color = t.CurrentInkColor;
            da.IsHighlighter = false;
            da.StylusTip = StylusTip.Ellipse;
            if (t.BrushInkStyleEnabled)
            {
                Matrix tip = Matrix.Identity;
                tip.Scale(InkToolViewModel.BrushTipSquash, 1.0);
                tip.Rotate(InkToolViewModel.BrushTipAngleDeg);
                da.StylusTipTransform = tip;
            }
            else
            {
                da.StylusTipTransform = Matrix.Identity;
            }
            da.Width = t.InkWidth / 2;
            da.Height = t.InkWidth / 2;
        }
        return da;
    }

    /// <summary>把波形点按画布实际尺寸缩放（四周留 18px 内边距，供粗笔尖完整显示）。</summary>
    private static void UpdatePreviewCanvas(InkCanvas canvas, Point[] wave, DrawingAttributes da)
    {
        double w = canvas.ActualWidth > 1 ? canvas.ActualWidth : 280;
        double h = canvas.ActualHeight > 1 ? canvas.ActualHeight : 88;
        const double xPad = 18;
        const double yPad = 18;
        double sx = (w - xPad * 2) / 280.0;
        double sy = (h - yPad * 2) / 60.0;
        var points = new StylusPointCollection();
        foreach (var p in wave)
            points.Add(new StylusPoint(xPad + (p.X - 10) * sx, yPad + p.Y * sy));
        canvas.Strokes.Add(new Stroke(points, da));
    }

    // ────────── 自定义取色（复用设置页取色浮窗）──────────

    private ColorPickerPopup? _penColorPickerPopup;
    private DateTime _penColorPickerClosedAt;
    private bool _penColorPickerOpen;

    /// <summary>光谱圆点击：打开/关闭取色浮窗；拖动取色即时更新预览，关闭时保存。</summary>
    private void PenColorCustom_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        if (_penColorPickerPopup is { IsVisible: true })
        {
            _penColorPickerPopup.Close();
            return;
        }
        if ((DateTime.UtcNow - _penColorPickerClosedAt).TotalMilliseconds < 300)
            return;
        var panel = new ColorPickerPanel();
        panel.SetColor(vm.InkTool.CustomPenColor);
        panel.SetRecentColors(vm.Settings.RecentInkColors);
        panel.ColorChanged += c =>
        {
            vm.InkTool.SetCustomInkColor(c);
            vm.InkTool.SetActiveTool(InkToolMode.Pen);
            UpdateCustomColorCenters();
            UpdateInkColorCheckmarks(InkToolViewModel.CustomColorIndex);
            RefreshInkPreview();
        };
        var popup = new ColorPickerPopup(panel);
        popup.Closed += (_, _) =>
        {
            _penColorPickerOpen = false;
            _penColorPickerClosedAt = DateTime.UtcNow;
            _penColorPickerPopup = null;
            RecordRecentInkColor(vm);
            SaveInkOptions();
        };
        _penColorPickerPopup = popup;
        _penColorPickerOpen = true;
        popup.ShowNear(sender as FrameworkElement ?? this);
    }

    /// <summary>关闭取色窗时记录当前自定义色：去重置顶，最多保留 8 个（与设置页最近强调色同款）。</summary>
    private static void RecordRecentInkColor(MainViewModel vm)
    {
        var c = vm.InkTool.CustomPenColor;
        var hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        var recent = vm.Settings.RecentInkColors ??= new();
        recent.RemoveAll(x => string.Equals(x, hex, StringComparison.OrdinalIgnoreCase));
        recent.Insert(0, hex);
        if (recent.Count > 8)
            recent.RemoveRange(8, recent.Count - 8);
    }

    /// <summary>多指书写开关（三页签共享）：写 VM → 三开关互同步 → 持久化（菜单保持打开）。</summary>
    private void MultiFingerToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_paletteReady || _syncingInkToggles) return;
        if (sender is not iNKORE.UI.WPF.Modern.Controls.ToggleSwitch ts || Vm is not { } vm)
            return;
        bool on = ts.IsOn;
        vm.InkTool.IsMultiFingerInk = on;
        _syncingInkToggles = true;
        ToggleSwitchMultiFingerHard.IsOn = on;
        ToggleSwitchMultiFingerSoft.IsOn = on;
        ToggleSwitchMultiFingerHighlighter.IsOn = on;
        ToggleSwitchMultiFingerLaser.IsOn = on;
        _syncingInkToggles = false;
        SaveInkOptions();
    }

    /// <summary>墨迹纠正开关（硬笔/软笔，全局共享）：写 VM → 两开关互同步 → 持久化（菜单保持打开）。</summary>
    private void InkToShapeToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_paletteReady || _syncingInkToggles) return;
        if (sender is not iNKORE.UI.WPF.Modern.Controls.ToggleSwitch ts || Vm is not { } vm)
            return;
        bool on = ts.IsOn;
        vm.InkTool.IsInkToShapeEnabled = on;
        _syncingInkToggles = true;
        ToggleSwitchInkToShapeHard.IsOn = on;
        ToggleSwitchInkToShapeSoft.IsOn = on;
        _syncingInkToggles = false;
        SaveInkOptions();
    }

    /// <summary>Pivot「硬笔/软笔/荧光笔」页签切换：VM 换入对应类型记忆的选项（压感随软/硬笔联动），
    /// 回填控件、刷新勾标并持久化。</summary>
    private void PivotInk_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Vm is not { } vm || PivotInk.SelectedIndex < 0)
            return;
        vm.InkTool.SwitchInkType((InkPenType)PivotInk.SelectedIndex);
        SyncActiveTabControls();
        ApplyPaletteColors();
        SaveInkOptions();
    }

    /// <summary>点击"画板"：请求主窗口进入画板模式（画板由 MainWindow 承载，浮动栏自身不管画板）。</summary>
    public event EventHandler? BoardRequested;

    private void BoardIcon_Click(object sender, RoutedEventArgs e)
        => BoardRequested?.Invoke(this, EventArgs.Empty);
}
