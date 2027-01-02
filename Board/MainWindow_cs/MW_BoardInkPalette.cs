#nullable disable warnings

using InkCanvasForPDF.Controls;
using InkCanvasForPDF.Services;
using InkCanvasForPDF.ViewModels;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace InkCanvasForPDF.Board
{
    /// <summary>画板墨迹菜单（与 PDF InkToolBar 新菜单同款）：11 固定色 + 光谱自定义色（真色轮）+ 最近颜色历史、
    /// 预览波形、粗细档位点、取色窗不关菜单。色号体系与 PDF 一致（0~11 固定色，12=自定义）。</summary>
    public partial class BoardView
    {
        // 固定色板顺序（与 PDF InkToolBar 2×6 色板一致）：黑、白、粉、红、橙、黄、浅绿、深绿、浅蓝、深蓝、紫
        private static readonly int[] BoardPaletteColorKeys = { 0, 5, 6, 1, 8, 4, 11, 2, 3, 9, 10 };
        private const int BoardCustomColorIndex = InkToolViewModel.CustomColorIndex;
        private static readonly double[] BoardWidthSteps = { 3, 7, 10, 15, 25 };
        private static ImageBrush _boardColorWheelBrush;

        private ColorPickerPopup _boardPenColorPickerPopup;
        private DateTime _boardPenColorPickerClosedAt;
        private bool _boardPenColorPickerOpen;

        /// <summary>当前画板自定义墨迹色（非法值回退默认粉 #C72EC7）。</summary>
        private Color BoardCustomPenColor
            => TryParseBoardHex(Settings.Canvas.CustomPenColor, out var c) ? c : Color.FromRgb(199, 46, 199);

        /// <summary>当前实际绘制颜色（自定义色号返回自定义色）。</summary>
        private Color BoardCurrentInkColor
            => inkColor == BoardCustomColorIndex
                ? BoardCustomPenColor
                : InkToolViewModel.PenColorMap.TryGetValue(inkColor, out var c) ? c : Colors.Black;

        private static bool IsValidBoardHex(string hex) => TryParseBoardHex(hex, out _);

        private static bool TryParseBoardHex(string value, out Color color)
        {
            color = default;
            if (string.IsNullOrWhiteSpace(value))
                return false;
            var text = value.Trim().TrimStart('#');
            if (text.Length != 6 || !int.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int n))
                return false;
            color = Color.FromRgb((byte)(n >> 16), (byte)((n >> 8) & 0xFF), (byte)(n & 0xFF));
            return true;
        }

        // ────────── 色板上色（固定 11 色 + 光谱自定义圆）──────────

        /// <summary>三页色块按固定色表上色；勾图按色块亮度选黑/白；光谱圆背景设真色轮并刷新自定义中心色/勾标。</summary>
        private void ApplyBoardPaletteColors()
        {
            if (BoardBorderPenColorBlackHard == null)
                return;
            var sets = new (int Key, Border Hard, Border Soft, Border Hl, Border Laser,
                Viewbox HardBox, Viewbox SoftBox, Viewbox HlBox, Viewbox LaserBox)[]
            {
                (0, BoardBorderPenColorBlackHard, BoardBorderPenColorBlackSoft, BoardBorderPenColorBlackHighlighter, BoardBorderPenColorBlackLaser,
                    BoardViewboxBtnColorBlackHardContent, BoardViewboxBtnColorBlackSoftContent, BoardViewboxBtnColorBlackHighlighterContent, BoardViewboxBtnColorBlackLaserContent),
                (5, BoardBorderPenColorWhiteHard, BoardBorderPenColorWhiteSoft, BoardBorderPenColorWhiteHighlighter, BoardBorderPenColorWhiteLaser,
                    BoardViewboxBtnColorWhiteHardContent, BoardViewboxBtnColorWhiteSoftContent, BoardViewboxBtnColorWhiteHighlighterContent, BoardViewboxBtnColorWhiteLaserContent),
                (6, BoardBorderPenColorPinkHard, BoardBorderPenColorPinkSoft, BoardBorderPenColorPinkHighlighter, BoardBorderPenColorPinkLaser,
                    BoardViewboxBtnColorPinkHardContent, BoardViewboxBtnColorPinkSoftContent, BoardViewboxBtnColorPinkHighlighterContent, BoardViewboxBtnColorPinkLaserContent),
                (1, BoardBorderPenColorRedHard, BoardBorderPenColorRedSoft, BoardBorderPenColorRedHighlighter, BoardBorderPenColorRedLaser,
                    BoardViewboxBtnColorRedHardContent, BoardViewboxBtnColorRedSoftContent, BoardViewboxBtnColorRedHighlighterContent, BoardViewboxBtnColorRedLaserContent),
                (8, BoardBorderPenColorOrangeHard, BoardBorderPenColorOrangeSoft, BoardBorderPenColorOrangeHighlighter, BoardBorderPenColorOrangeLaser,
                    BoardViewboxBtnColorOrangeHardContent, BoardViewboxBtnColorOrangeSoftContent, BoardViewboxBtnColorOrangeHighlighterContent, BoardViewboxBtnColorOrangeLaserContent),
                (4, BoardBorderPenColorYellowHard, BoardBorderPenColorYellowSoft, BoardBorderPenColorYellowHighlighter, BoardBorderPenColorYellowLaser,
                    BoardViewboxBtnColorYellowHardContent, BoardViewboxBtnColorYellowSoftContent, BoardViewboxBtnColorYellowHighlighterContent, BoardViewboxBtnColorYellowLaserContent),
                (11, BoardBorderPenColorLightGreenHard, BoardBorderPenColorLightGreenSoft, BoardBorderPenColorLightGreenHighlighter, BoardBorderPenColorLightGreenLaser,
                    BoardViewboxBtnColorLightGreenHardContent, BoardViewboxBtnColorLightGreenSoftContent, BoardViewboxBtnColorLightGreenHighlighterContent, BoardViewboxBtnColorLightGreenLaserContent),
                (2, BoardBorderPenColorGreenHard, BoardBorderPenColorGreenSoft, BoardBorderPenColorGreenHighlighter, BoardBorderPenColorGreenLaser,
                    BoardViewboxBtnColorGreenHardContent, BoardViewboxBtnColorGreenSoftContent, BoardViewboxBtnColorGreenHighlighterContent, BoardViewboxBtnColorGreenLaserContent),
                (3, BoardBorderPenColorBlueHard, BoardBorderPenColorBlueSoft, BoardBorderPenColorBlueHighlighter, BoardBorderPenColorBlueLaser,
                    BoardViewboxBtnColorBlueHardContent, BoardViewboxBtnColorBlueSoftContent, BoardViewboxBtnColorBlueHighlighterContent, BoardViewboxBtnColorBlueLaserContent),
                (9, BoardBorderPenColorDeepBlueHard, BoardBorderPenColorDeepBlueSoft, BoardBorderPenColorDeepBlueHighlighter, BoardBorderPenColorDeepBlueLaser,
                    BoardViewboxBtnColorDeepBlueHardContent, BoardViewboxBtnColorDeepBlueSoftContent, BoardViewboxBtnColorDeepBlueHighlighterContent, BoardViewboxBtnColorDeepBlueLaserContent),
                (10, BoardBorderPenColorPurpleHard, BoardBorderPenColorPurpleSoft, BoardBorderPenColorPurpleHighlighter, BoardBorderPenColorPurpleLaser,
                    BoardViewboxBtnColorPurpleHardContent, BoardViewboxBtnColorPurpleSoftContent, BoardViewboxBtnColorPurpleHighlighterContent, BoardViewboxBtnColorPurpleLaserContent),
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
                bool blackCheck = IsBoardLightColor(color);
                SetBoardCheckSource(s.HardBox, blackCheck);
                SetBoardCheckSource(s.SoftBox, blackCheck);
                SetBoardCheckSource(s.HlBox, blackCheck);
                SetBoardCheckSource(s.LaserBox, blackCheck);
            }
            UpdateBoardCustomColorCenters();
            _boardColorWheelBrush ??= CreateBoardColorWheelBrush(96);
            BoardBorderPenColorCustomHard.Background = _boardColorWheelBrush;
            BoardBorderPenColorCustomSoft.Background = _boardColorWheelBrush;
            BoardBorderPenColorCustomHighlighter.Background = _boardColorWheelBrush;
            BoardBorderPenColorCustomLaser.Background = _boardColorWheelBrush;
            UpdateBoardInkColorCheckmarks(inkColor);
        }

        /// <summary>色块亮度判定（白/黄/浅绿等浅色块用黑色勾，其余用白色勾）。</summary>
        private static bool IsBoardLightColor(Color c)
            => 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B > 150;

        /// <summary>设置色块勾图的黑/白版本。</summary>
        private static void SetBoardCheckSource(Viewbox box, bool black)
        {
            if (box?.Child is Image img)
                img.Source = new BitmapImage(new Uri(black
                    ? "pack://application:,,,/Resources/Icons-png/checked-black.png"
                    : "pack://application:,,,/Resources/Icons-png/checked-white.png"));
        }

        /// <summary>光谱圆中心小圆显示当前自定义色（勾图按自定义色亮度选黑/白）。</summary>
        private void UpdateBoardCustomColorCenters()
        {
            var color = BoardCustomPenColor;
            var brush = new SolidColorBrush(color);
            BoardBorderPenColorCustomCenterHard.Background = brush;
            BoardBorderPenColorCustomCenterSoft.Background = brush;
            BoardBorderPenColorCustomCenterHighlighter.Background = brush;
            BoardBorderPenColorCustomCenterLaser.Background = brush;
            bool blackCheck = IsBoardLightColor(color);
            SetBoardCheckSource(BoardViewboxBtnColorCustomHardContent, blackCheck);
            SetBoardCheckSource(BoardViewboxBtnColorCustomSoftContent, blackCheck);
            SetBoardCheckSource(BoardViewboxBtnColorCustomHighlighterContent, blackCheck);
            SetBoardCheckSource(BoardViewboxBtnColorCustomLaserContent, blackCheck);
        }

        /// <summary>选中色显示勾标（checked-*.png），其余隐藏；三个页签同刷，自定义色额外显示中心圆。</summary>
        private void UpdateBoardInkColorCheckmarks(int color)
        {
            if (BoardViewboxBtnColorBlackHardContent == null)
                return;
            var sets = new (int Key, Viewbox Hard, Viewbox Soft, Viewbox Hl, Viewbox Laser,
                Border HardCenter, Border SoftCenter, Border HlCenter, Border LaserCenter)[]
            {
                (0, BoardViewboxBtnColorBlackHardContent, BoardViewboxBtnColorBlackSoftContent, BoardViewboxBtnColorBlackHighlighterContent, BoardViewboxBtnColorBlackLaserContent,
                    BoardBorderPenColorCustomCenterHard, BoardBorderPenColorCustomCenterSoft, BoardBorderPenColorCustomCenterHighlighter, BoardBorderPenColorCustomCenterLaser),
                (5, BoardViewboxBtnColorWhiteHardContent, BoardViewboxBtnColorWhiteSoftContent, BoardViewboxBtnColorWhiteHighlighterContent, BoardViewboxBtnColorWhiteLaserContent,
                    BoardBorderPenColorCustomCenterHard, BoardBorderPenColorCustomCenterSoft, BoardBorderPenColorCustomCenterHighlighter, BoardBorderPenColorCustomCenterLaser),
                (6, BoardViewboxBtnColorPinkHardContent, BoardViewboxBtnColorPinkSoftContent, BoardViewboxBtnColorPinkHighlighterContent, BoardViewboxBtnColorPinkLaserContent,
                    BoardBorderPenColorCustomCenterHard, BoardBorderPenColorCustomCenterSoft, BoardBorderPenColorCustomCenterHighlighter, BoardBorderPenColorCustomCenterLaser),
                (1, BoardViewboxBtnColorRedHardContent, BoardViewboxBtnColorRedSoftContent, BoardViewboxBtnColorRedHighlighterContent, BoardViewboxBtnColorRedLaserContent,
                    BoardBorderPenColorCustomCenterHard, BoardBorderPenColorCustomCenterSoft, BoardBorderPenColorCustomCenterHighlighter, BoardBorderPenColorCustomCenterLaser),
                (8, BoardViewboxBtnColorOrangeHardContent, BoardViewboxBtnColorOrangeSoftContent, BoardViewboxBtnColorOrangeHighlighterContent, BoardViewboxBtnColorOrangeLaserContent,
                    BoardBorderPenColorCustomCenterHard, BoardBorderPenColorCustomCenterSoft, BoardBorderPenColorCustomCenterHighlighter, BoardBorderPenColorCustomCenterLaser),
                (4, BoardViewboxBtnColorYellowHardContent, BoardViewboxBtnColorYellowSoftContent, BoardViewboxBtnColorYellowHighlighterContent, BoardViewboxBtnColorYellowLaserContent,
                    BoardBorderPenColorCustomCenterHard, BoardBorderPenColorCustomCenterSoft, BoardBorderPenColorCustomCenterHighlighter, BoardBorderPenColorCustomCenterLaser),
                (11, BoardViewboxBtnColorLightGreenHardContent, BoardViewboxBtnColorLightGreenSoftContent, BoardViewboxBtnColorLightGreenHighlighterContent, BoardViewboxBtnColorLightGreenLaserContent,
                    BoardBorderPenColorCustomCenterHard, BoardBorderPenColorCustomCenterSoft, BoardBorderPenColorCustomCenterHighlighter, BoardBorderPenColorCustomCenterLaser),
                (2, BoardViewboxBtnColorGreenHardContent, BoardViewboxBtnColorGreenSoftContent, BoardViewboxBtnColorGreenHighlighterContent, BoardViewboxBtnColorGreenLaserContent,
                    BoardBorderPenColorCustomCenterHard, BoardBorderPenColorCustomCenterSoft, BoardBorderPenColorCustomCenterHighlighter, BoardBorderPenColorCustomCenterLaser),
                (3, BoardViewboxBtnColorBlueHardContent, BoardViewboxBtnColorBlueSoftContent, BoardViewboxBtnColorBlueHighlighterContent, BoardViewboxBtnColorBlueLaserContent,
                    BoardBorderPenColorCustomCenterHard, BoardBorderPenColorCustomCenterSoft, BoardBorderPenColorCustomCenterHighlighter, BoardBorderPenColorCustomCenterLaser),
                (9, BoardViewboxBtnColorDeepBlueHardContent, BoardViewboxBtnColorDeepBlueSoftContent, BoardViewboxBtnColorDeepBlueHighlighterContent, BoardViewboxBtnColorDeepBlueLaserContent,
                    BoardBorderPenColorCustomCenterHard, BoardBorderPenColorCustomCenterSoft, BoardBorderPenColorCustomCenterHighlighter, BoardBorderPenColorCustomCenterLaser),
                (10, BoardViewboxBtnColorPurpleHardContent, BoardViewboxBtnColorPurpleSoftContent, BoardViewboxBtnColorPurpleHighlighterContent, BoardViewboxBtnColorPurpleLaserContent,
                    BoardBorderPenColorCustomCenterHard, BoardBorderPenColorCustomCenterSoft, BoardBorderPenColorCustomCenterHighlighter, BoardBorderPenColorCustomCenterLaser),
                (BoardCustomColorIndex, BoardViewboxBtnColorCustomHardContent, BoardViewboxBtnColorCustomSoftContent, BoardViewboxBtnColorCustomHighlighterContent, BoardViewboxBtnColorCustomLaserContent,
                    BoardBorderPenColorCustomCenterHard, BoardBorderPenColorCustomCenterSoft, BoardBorderPenColorCustomCenterHighlighter, BoardBorderPenColorCustomCenterLaser),
            };
            foreach (var s in sets)
            {
                bool selected = s.Key == color;
                var vis = selected ? Visibility.Visible : Visibility.Collapsed;
                s.Hard.Visibility = vis;
                s.Soft.Visibility = vis;
                s.Hl.Visibility = vis;
                s.Laser.Visibility = vis;
                if (s.Key == BoardCustomColorIndex)
                {
                    s.HardCenter.Visibility = vis;
                    s.SoftCenter.Visibility = vis;
                    s.HlCenter.Visibility = vis;
                    s.LaserCenter.Visibility = vis;
                }
            }
        }

        /// <summary>生成 HSV 真色轮画刷（圆心顶部起红色、顺时针色相环，圆外透明），缓存复用。</summary>
        private static ImageBrush CreateBoardColorWheelBrush(int size)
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

        // ────────── 颜色选择（11 固定色 + 光谱自定义，三页签共用同一色号）──────────

        private void BoardBtnColorBlack_Click(object sender, MouseButtonEventArgs e) => BoardSetInkColor(0);
        private void BoardBtnColorWhite_Click(object sender, MouseButtonEventArgs e) => BoardSetInkColor(5);
        private void BoardBtnColorPink_Click(object sender, MouseButtonEventArgs e) => BoardSetInkColor(6);
        private void BoardBtnColorRed_Click(object sender, MouseButtonEventArgs e) => BoardSetInkColor(1);
        private void BoardBtnColorOrange_Click(object sender, MouseButtonEventArgs e) => BoardSetInkColor(8);
        private void BoardBtnColorYellow_Click(object sender, MouseButtonEventArgs e) => BoardSetInkColor(4);
        private void BoardBtnColorLightGreen_Click(object sender, MouseButtonEventArgs e) => BoardSetInkColor(11);
        private void BoardBtnColorGreen_Click(object sender, MouseButtonEventArgs e) => BoardSetInkColor(2);
        private void BoardBtnColorBlue_Click(object sender, MouseButtonEventArgs e) => BoardSetInkColor(3);
        private void BoardBtnColorDeepBlue_Click(object sender, MouseButtonEventArgs e) => BoardSetInkColor(9);
        private void BoardBtnColorPurple_Click(object sender, MouseButtonEventArgs e) => BoardSetInkColor(10);

        /// <summary>设置墨迹颜色：更新选中勾标 + 关闭墨迹菜单（点任意色块即关，与 PDF 一致）。</summary>
        private void BoardSetInkColor(int color)
        {
            CheckLastColor(color);
            PopupFlyAnimator.FlyOut(BoardPenPalettePopup, BoardPenPalette);
        }

        // 画板左侧「颜色」快捷栏（选中笔画改色）：黑/白/粉/红/橙/黄/浅绿/深蓝/紫（与调色盘新色对应）
        private void BtnColorBlack_Click(object sender, RoutedEventArgs e) => CheckLastColor(0);
        private void BtnColorWhite_Click(object sender, RoutedEventArgs e) => CheckLastColor(5);
        private void BtnColorPink_Click(object sender, RoutedEventArgs e) => CheckLastColor(6);
        private void BtnColorRed_Click(object sender, RoutedEventArgs e) => CheckLastColor(1);
        private void BtnColorOrange_Click(object sender, RoutedEventArgs e) => CheckLastColor(8);
        private void BtnColorYellow_Click(object sender, RoutedEventArgs e) => CheckLastColor(4);
        private void BtnColorGreen_Click(object sender, RoutedEventArgs e) => CheckLastColor(11);
        private void BtnColorBlue_Click(object sender, RoutedEventArgs e) => CheckLastColor(9);
        private void BtnColorPurple_Click(object sender, RoutedEventArgs e) => CheckLastColor(10);

        // ────────── 自定义取色（复用 ColorPickerPanel / ColorPickerPopup，带最近颜色历史）──────────

        /// <summary>光谱圆点击：打开/关闭取色浮窗；拖动取色即时更新画板笔色与预览（不关墨迹菜单），关闭时记录最近色并保存。</summary>
        private void BoardPenColorCustom_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_boardPenColorPickerPopup is { IsVisible: true })
            {
                _boardPenColorPickerPopup.Close();
                return;
            }
            if ((DateTime.UtcNow - _boardPenColorPickerClosedAt).TotalMilliseconds < 300)
                return;
            var panel = new ColorPickerPanel();
            panel.SetColor(BoardCustomPenColor);
            if (Vm is { } vm)
                panel.SetRecentColors(vm.Settings.RecentInkColors);
            panel.ColorChanged += c =>
            {
                Settings.Canvas.CustomPenColor = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
                inkColor = BoardCustomColorIndex;
                SaveActiveColorToStore();
                ApplyBoardInkDrawingAttributes();
                ApplyBoardPaletteColors();
                RefreshBoardInkPreview();
            };
            var popup = new ColorPickerPopup(panel);
            popup.Closed += (_, _) =>
            {
                _boardPenColorPickerOpen = false;
                _boardPenColorPickerClosedAt = DateTime.UtcNow;
                _boardPenColorPickerPopup = null;
                RecordBoardRecentInkColor();
                SaveSettingsToFile();
                if (Vm is { } vm2)
                    SettingsService.Save(vm2.Settings);
            };
            _boardPenColorPickerPopup = popup;
            _boardPenColorPickerOpen = true;
            popup.ShowNear(sender as FrameworkElement ?? this);
        }

        /// <summary>关闭取色窗时记录当前自定义色：去重置顶，最多保留 8 个（与 PDF/设置页最近颜色同款，共用 RecentInkColors）。</summary>
        private void RecordBoardRecentInkColor()
        {
            if (Vm is not { } vm)
                return;
            var c = BoardCustomPenColor;
            var hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            var recent = vm.Settings.RecentInkColors ??= new List<string>();
            recent.RemoveAll(x => string.Equals(x, hex, StringComparison.OrdinalIgnoreCase));
            recent.Insert(0, hex);
            if (recent.Count > 8)
                recent.RemoveRange(8, recent.Count - 8);
        }

        // ────────── 墨迹预览（真实 InkCanvas 双波笔迹，与 PDF 同款）──────────

        /// <summary>按当前活动页签重绘预览笔迹（颜色/粗细/荧光笔不透明度跟随画板当前值）。</summary>
        private void RefreshBoardInkPreview()
        {
            if (BoardPreviewInkHard == null || BoardPreviewInkSoft == null || BoardPreviewInkHighlighter == null || BoardPreviewInkLaser == null)
                return;
            var wave = BuildBoardWavePoints();
            var da = CreateBoardPreviewAttributes();
            BoardPreviewInkHard.Strokes.Clear();
            BoardPreviewInkSoft.Strokes.Clear();
            BoardPreviewInkHighlighter.Strokes.Clear();
            BoardPreviewInkLaser.Strokes.Clear();
            var canvas = BoardPivotInk.SelectedIndex switch
            {
                0 => BoardPreviewInkHard,
                1 => BoardPreviewInkSoft,
                2 => BoardPreviewInkHighlighter,
                _ => BoardPreviewInkLaser
            };
            if (BoardPivotInk.SelectedIndex == 3)
            {
                // 激光笔预览：先叠一条居中光晕（同笔色半透明、宽度随粗细放大），再画主笔迹
                var sc = BoardCurrentInkColor;
                var glowDa = da.Clone();
                glowDa.Color = Color.FromArgb(85, sc.R, sc.G, sc.B);
                glowDa.Width = glowDa.Height = da.Width * 1.8 + 2;
                UpdateBoardPreviewCanvas(canvas, wave, glowDa);
            }
            UpdateBoardPreviewCanvas(canvas, wave, da);
            if (BoardPivotInk.SelectedIndex == 3)
            {
                // 激光笔预览：主笔后居中叠加白色内芯（宽 = 主笔宽×0.5）→ 整条墨迹边缘为选中色、中间为白色
                var coreDa = da.Clone();
                coreDa.Color = Color.FromArgb(255, 255, 255, 255);
                coreDa.Width = coreDa.Height = da.Width * 0.5;
                UpdateBoardPreviewCanvas(canvas, wave, coreDa);
            }
        }

        /// <summary>预览波形采样（300×60 坐标系，一上一下，左右端微差）。</summary>
        private static Point[] BuildBoardWavePoints()
        {
            Point p0 = new(10, 36), c1 = new(50, 6), c2 = new(90, 0), p1 = new(150, 30),
                  c3 = new(210, 60), c4 = new(250, 58), p2 = new(290, 24);
            var pts = new List<Point>(62);
            for (int i = 0; i <= 30; i++)
                pts.Add(BoardCubicPoint(p0, c1, c2, p1, i / 30.0));
            for (int i = 1; i <= 30; i++)
                pts.Add(BoardCubicPoint(p1, c3, c4, p2, i / 30.0));
            return pts.ToArray();
        }

        private static Point BoardCubicPoint(Point a, Point b, Point c, Point d, double t)
        {
            double u = 1 - t;
            double x = u * u * u * a.X + 3 * u * u * t * b.X + 3 * u * t * t * c.X + t * t * t * d.X;
            double y = u * u * u * a.Y + 3 * u * u * t * b.Y + 3 * u * t * t * c.Y + t * t * t * d.Y;
            return new Point(x, y);
        }

        /// <summary>预览笔迹属性（与实际书写笔尖同源：毛笔斜椭圆/圆点，荧光笔竖矩形/椭圆，静态笔迹忽略压感）。</summary>
        private DrawingAttributes CreateBoardPreviewAttributes()
        {
            var da = new DrawingAttributes { FitToCurve = true, IgnorePressure = true, StylusTip = StylusTip.Ellipse };
            var color = BoardCurrentInkColor;
            if (boardInkType == 3)
            {
                // 激光笔：恒定宽度、圆头、粗细不除二（实际屏幕宽度 = 滑块值 = InkWidth×2）
                da.Color = color;
                da.IsHighlighter = false;
                da.StylusTip = StylusTip.Ellipse;
                da.StylusTipTransform = Matrix.Identity;
                da.Width = Settings.Canvas.InkWidth * 2;
                da.Height = Settings.Canvas.InkWidth * 2;
                return da;
            }
            if (boardInkType == 2)
            {
                da.Color = Color.FromArgb((byte)Math.Clamp(Settings.Canvas.InkAlpha, 20, 240), color.R, color.G, color.B);
                da.IsHighlighter = true;
                da.StylusTipTransform = Matrix.Identity;
                da.Height = Math.Min(30 + Settings.Canvas.InkWidth * 2, 30);
                if (_highlighterInkStyleEnabled)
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
                da.Color = color;
                da.IsHighlighter = false;
                da.StylusTip = StylusTip.Ellipse;
                if (_brushInkStyleEnabled)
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
                da.Width = Settings.Canvas.InkWidth;
                da.Height = Settings.Canvas.InkWidth;
            }
            return da;
        }

        /// <summary>把波形点按画布实际尺寸缩放（四周留 18px 内边距，供粗笔尖完整显示）。</summary>
        private static void UpdateBoardPreviewCanvas(InkCanvas canvas, Point[] wave, DrawingAttributes da)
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

        // ────────── 粗细档位点（3 / 7 / 10 / 15 / 25）──────────

        /// <summary>点选档位：设置当前页签对应滑块值（复用滑块 ValueChanged 写设置/刷预览）。</summary>
        private void BoardInkWidthDot_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.Tag is not string tag || !double.TryParse(tag, out double width))
                return;
            switch (BoardPivotInk.SelectedIndex)
            {
                case 0: BoardInkWidthSlider.Value = width; break;
                case 1: BoardInkWidthSliderSoft.Value = width; break;
                case 2: BoardInkHighlighterWidthSlider.Value = width; break;
                case 3: BoardInkWidthSliderLaser.Value = width; break;
            }
        }

        /// <summary>滑块值命中档位时给对应点套强调色圆环，否则全部透明（非档位值不选中任何点）。</summary>
        private void UpdateBoardWidthDots()
        {
            if (BoardPivotInk == null || BoardWidthDot3Hard == null)
                return;
            Border[] dots = BoardPivotInk.SelectedIndex switch
            {
                0 => new[] { BoardWidthDot3Hard, BoardWidthDot7Hard, BoardWidthDot10Hard, BoardWidthDot15Hard, BoardWidthDot25Hard },
                1 => new[] { BoardWidthDot3Soft, BoardWidthDot7Soft, BoardWidthDot10Soft, BoardWidthDot15Soft, BoardWidthDot25Soft },
                2 => new[] { BoardWidthDot3Highlighter, BoardWidthDot7Highlighter, BoardWidthDot10Highlighter, BoardWidthDot15Highlighter, BoardWidthDot25Highlighter },
                _ => new[] { BoardWidthDot3Laser, BoardWidthDot7Laser, BoardWidthDot10Laser, BoardWidthDot15Laser, BoardWidthDot25Laser }
            };
            double value = BoardPivotInk.SelectedIndex switch
            {
                0 => BoardInkWidthSlider.Value,
                1 => BoardInkWidthSliderSoft.Value,
                2 => BoardInkHighlighterWidthSlider.Value,
                _ => BoardInkWidthSliderLaser.Value
            };
            var accent = new SolidColorBrush((Color)ColorConverter.ConvertFromString(Vm?.Settings.AccentColor ?? "#005FB0"));
            for (int i = 0; i < dots.Length; i++)
                dots[i].BorderBrush = Math.Abs(value - BoardWidthSteps[i]) < 0.01 ? accent : Brushes.Transparent;
        }

        /// <summary>打开菜单前统一回填：滑块/档位点/色板/中心色/勾标/预览。</summary>
        private void RefreshBoardInkMenu()
        {
            SyncBoardInkControls();
            ApplyBoardPaletteColors();
            UpdateBoardWidthDots();
            RefreshBoardInkPreview();
        }
    }
}
