using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace InkCanvasForPDF.Controls;

/// <summary>自绘主题色取色器（对齐设计稿）：左侧正方形「色相×饱和度」光谱、右侧竖条显示当前选中颜色、
/// 下方明度滑条（黑→当前色）、HEX 输入框。用户操作后抛 <see cref="ColorChanged"/>；
/// 程序化 <see cref="SetColor"/> 不抛事件。</summary>
public partial class ColorPickerPanel : UserControl
{
    private const double SpectrumSize = 254;

    private double _hue = 338;          // 0~360
    private double _saturation = 0.47;  // 0~1
    private double _value = 1;          // 0~1
    private bool _updating;             // 程序化回填期间不抛事件

    private const int MaxRecentColors = 8;
    private readonly List<(Border Swatch, Image Check, string Hex)> _recentSwatches = new();
    private static readonly ImageSource CheckOnLightSwatch = LoadCheckImage("pack://application:,,,/Resources/Icons-png/checked-black.png");
    private static readonly ImageSource CheckOnDarkSwatch = LoadCheckImage("pack://application:,,,/Resources/Icons-png/checked-white.png");

    /// <summary>用户拖动/输入改变了颜色。</summary>
    public event Action<Color>? ColorChanged;

    /// <summary>即将进入全屏吸管（宿主窗口据此临时忽略失焦关闭）。</summary>
    public event Action? ScreenPickStarted;

    /// <summary>全屏吸管结束（无论取色或取消）。</summary>
    public event Action? ScreenPickFinished;

    /// <summary>当前选中颜色。</summary>
    public Color SelectedColor => ColorFromHsv(_hue, _saturation, _value);

    public ColorPickerPanel()
    {
        InitializeComponent();
        Loaded += (_, _) => Render();
    }

    /// <summary>程序化设置颜色（不触发 ColorChanged），用于打开弹层时回填。</summary>
    public void SetColor(Color color)
    {
        _updating = true;
        try
        {
            var (h, s, v) = ToHsv(color);
            _hue = h;
            _saturation = s;
            _value = v;
            Render();
        }
        finally
        {
            _updating = false;
        }
    }

    private void Render()
    {
        var color = ColorFromHsv(_hue, _saturation, _value);

        ColorPreviewBorder.Background = new SolidColorBrush(color);

        double w = SpectrumSurface.ActualWidth > 0 ? SpectrumSurface.ActualWidth : SpectrumSize;
        double h = SpectrumSurface.ActualHeight > 0 ? SpectrumSurface.ActualHeight : SpectrumSize;
        Canvas.SetLeft(SpectrumKnob, Math.Clamp(_hue / 360.0 * w, 8, w - 8) - 8);
        Canvas.SetTop(SpectrumKnob, Math.Clamp((1 - _saturation) * h, 8, h - 8) - 8);
        // 圆环按光谱纵向高度判色：靠上（高饱和）白环，下段发白区域转黑环
        SpectrumKnob.Stroke = 1 - _saturation > 0.62 ? Brushes.Black : Brushes.White;

        BrightnessRail.Fill = new LinearGradientBrush(Colors.Black, ColorFromHsv(_hue, _saturation, 1), 0);
        double trackWidth = BrightnessCanvas.ActualWidth > 0 ? BrightnessCanvas.ActualWidth : 292;
        BrightnessRail.Width = trackWidth;
        Canvas.SetLeft(BrightnessThumb, _value * (trackWidth - 16));

        if (!HexBox.IsKeyboardFocusWithin)
            HexBox.Text = $"#{color.R:X2}{color.G:X2}{color.B:X2}";

        UpdateRecentSelection();
    }

    /// <summary>设置最近颜色行（最多 8 个；非法/重复项跳过）。</summary>
    public void SetRecentColors(IReadOnlyList<string>? colors)
    {
        _recentSwatches.Clear();
        RecentColorsPanel.Children.Clear();
        if (colors is not null)
        {
            foreach (var raw in colors)
            {
                if (_recentSwatches.Count >= MaxRecentColors)
                    break;
                if (!TryParseHex(raw, out var color))
                    continue;
                string hex = HexOf(color);
                bool duplicate = false;
                foreach (var item in _recentSwatches)
                {
                    if (string.Equals(item.Hex, hex, StringComparison.OrdinalIgnoreCase))
                    {
                        duplicate = true;
                        break;
                    }
                }
                if (duplicate)
                    continue;
                RecentColorsPanel.Children.Add(CreateRecentSwatch(color));
            }
        }
        RecentColorsPanel.Visibility = _recentSwatches.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateRecentSelection();
    }

    private Border CreateRecentSwatch(Color color)
    {
        string hex = HexOf(color);
        var check = new Image
        {
            Width = 16,
            Height = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            // 浅色块配黑勾、深色块配白勾
            Source = IsLight(color) ? CheckOnLightSwatch : CheckOnDarkSwatch,
        };
        var swatch = new Border
        {
            Width = 32,
            Height = 32,
            Margin = new Thickness(4, 0, 0, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(color),
            Cursor = Cursors.Hand,
            Child = check,
            ToolTip = hex,
        };
        swatch.SetResourceReference(Border.BorderBrushProperty, "CardBorderBrush");
        swatch.MouseLeftButtonUp += (_, e) =>
        {
            var (h, s, v) = ToHsv(color);
            _hue = h;
            _saturation = s;
            _value = v;
            Render();
            NotifyColorChanged();
            e.Handled = true;
        };
        _recentSwatches.Add((swatch, check, hex));
        return swatch;
    }

    /// <summary>当前颜色与某个最近色块相同时显示勾选。</summary>
    private void UpdateRecentSelection()
    {
        string current = HexOf(ColorFromHsv(_hue, _saturation, _value));
        foreach (var (_, check, hex) in _recentSwatches)
            check.Visibility = string.Equals(hex, current, StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible
                : Visibility.Collapsed;
    }

    private static bool TryParseHex(string? value, out Color color)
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

    private static string HexOf(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    private static bool IsLight(Color c) => (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255 > 0.7;

    private static ImageSource LoadCheckImage(string uri)
    {
        var image = new BitmapImage(new Uri(uri, UriKind.Absolute));
        image.Freeze();
        return image;
    }

    private void NotifyColorChanged()
    {
        if (!_updating)
            ColorChanged?.Invoke(SelectedColor);
    }

    private void SpectrumSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        SpectrumSurface.CaptureMouse();
        UpdateFromSpectrum(e.GetPosition(SpectrumSurface));
    }

    private void SpectrumSurface_MouseMove(object sender, MouseEventArgs e)
    {
        if (SpectrumSurface.IsMouseCaptured)
            UpdateFromSpectrum(e.GetPosition(SpectrumSurface));
    }

    private void SpectrumSurface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        => SpectrumSurface.ReleaseMouseCapture();

    private void BrightnessCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        BrightnessCanvas.CaptureMouse();
        UpdateFromBrightness(e.GetPosition(BrightnessCanvas));
    }

    private void BrightnessCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (BrightnessCanvas.IsMouseCaptured)
            UpdateFromBrightness(e.GetPosition(BrightnessCanvas));
    }

    private void BrightnessCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        => BrightnessCanvas.ReleaseMouseCapture();

    private void UpdateFromSpectrum(Point p)
    {
        double w = SpectrumSurface.ActualWidth;
        double h = SpectrumSurface.ActualHeight;
        if (w <= 0 || h <= 0)
            return;
        _hue = Math.Clamp(p.X / w * 360, 0, 359.9);
        _saturation = Math.Clamp(1 - p.Y / h, 0, 1);
        Render();
        NotifyColorChanged();
    }

    private void UpdateFromBrightness(Point p)
    {
        double w = BrightnessCanvas.ActualWidth;
        if (w <= 0)
            return;
        _value = Math.Clamp(p.X / w, 0, 1);
        Render();
        NotifyColorChanged();
    }

    private void EyedropperButton_Click(object sender, RoutedEventArgs e)
    {
        ScreenPickStarted?.Invoke();
        try
        {
            var picked = ScreenColorPicker.Pick(Window.GetWindow(this));
            if (picked is not { } color)
                return;
            SetColor(color);
            NotifyColorChanged();   // 吸管取色属于用户操作：立即应用
        }
        finally
        {
            ScreenPickFinished?.Invoke();
        }
    }

    private void HexBox_LostFocus(object sender, RoutedEventArgs e) => CommitHex();

    private void HexBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitHex();
            e.Handled = true;
        }
    }

    private void CommitHex()
    {
        var text = (HexBox.Text ?? string.Empty).Trim().TrimStart('#');
        if (text.Length == 6 && int.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int n))
        {
            var (h, s, v) = ToHsv(Color.FromRgb((byte)(n >> 16), (byte)((n >> 8) & 0xFF), (byte)(n & 0xFF)));
            _hue = h;
            _saturation = s;
            _value = v;
            Render();
            NotifyColorChanged();
            return;
        }
        Render();   // 非法输入：还原显示
    }

    private static Color ColorFromHsv(double h, double s, double v)
    {
        h = (h % 360 + 360) % 360;
        double c = v * s;
        double x = c * (1 - Math.Abs(h / 60 % 2 - 1));
        double m = v - c;
        double r = 0, g = 0, b = 0;
        if (h < 60) { r = c; g = x; }
        else if (h < 120) { r = x; g = c; }
        else if (h < 180) { g = c; b = x; }
        else if (h < 240) { g = x; b = c; }
        else if (h < 300) { r = x; b = c; }
        else { r = c; b = x; }
        return Color.FromRgb(
            (byte)Math.Round((r + m) * 255),
            (byte)Math.Round((g + m) * 255),
            (byte)Math.Round((b + m) * 255));
    }

    private static (double h, double s, double v) ToHsv(Color color)
    {
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double d = max - min;
        double h = 0;
        if (d > 0)
        {
            if (max == r) h = 60 * ((g - b) / d % 6);
            else if (max == g) h = 60 * ((b - r) / d + 2);
            else h = 60 * ((r - g) / d + 4);
        }
        if (h < 0) h += 360;
        return (h, max > 0 ? d / max : 0, max);
    }
}
