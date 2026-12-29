using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Bitmap = System.Drawing.Bitmap;
using CopyPixelOperation = System.Drawing.CopyPixelOperation;
using DrawingSize = System.Drawing.Size;
using Graphics = System.Drawing.Graphics;
using MediaColor = System.Windows.Media.Color;
using PixelFormat = System.Drawing.Imaging.PixelFormat;
using WinFormsSystemInformation = System.Windows.Forms.SystemInformation;

namespace InkCanvasForPDF.Controls;

/// <summary>全屏吸管取色：先抓虚拟屏幕快照，再弹出带灰色遮罩的置顶窗口。
/// 十字光标 + 圆形放大镜跟随；按住左键滑动、抬起时从快照取色；右键/Esc 取消。
/// 从快照取色可避免灰色遮罩影响真实颜色。</summary>
public static class ScreenColorPicker
{
    /// <summary>进入吸管模式；返回 null 表示取消。</summary>
    public static MediaColor? Pick(Window? owner)
    {
        var bounds = WinFormsSystemInformation.VirtualScreen;
        var snapshot = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
        try
        {
            using (var graphics = Graphics.FromImage(snapshot))
            {
                graphics.CopyFromScreen(bounds.X, bounds.Y, 0, 0,
                    new DrawingSize(bounds.Width, bounds.Height), CopyPixelOperation.SourceCopy);
            }

            var source = CreateBitmapSource(snapshot);
            var window = new PickerWindow(snapshot, source, bounds.X, bounds.Y);
            if (owner is { IsLoaded: true })
                window.Owner = owner;
            // 不用 ShowDialog：其 EnableThreadWindows 会禁用/恢复本线程全部窗口并改激活，取色返回后
            // 颜色选取器窗口的激活/层级/命中状态异常，点击 popup 或主窗口会穿透到下方窗口。
            // Show + DispatcherFrame 保持等效模态（吸管窗全屏 Topmost 拦截输入），不触碰其它窗口状态。
            var frame = new DispatcherFrame();
            window.Closed += (_, _) => frame.Continue = false;
            window.Show();
            Dispatcher.PushFrame(frame);
            return window.PickedColor;
        }
        finally
        {
            snapshot.Dispose();
        }
    }

    private static BitmapSource CreateBitmapSource(Bitmap bitmap)
    {
        IntPtr hBitmap = bitmap.GetHbitmap();
        try
        {
            var source = Imaging.CreateBitmapSourceFromHBitmap(hBitmap, IntPtr.Zero, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        finally
        {
            DeleteObject(hBitmap);
        }
    }

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    private sealed class PickerWindow : Window
    {
        private const int CropSize = 11;
        private const double MagnifierSize = 120;

        private readonly Bitmap _snapshot;
        private readonly BitmapSource _snapshotSource;
        private readonly int _virtualLeft;
        private readonly int _virtualTop;
        private readonly Canvas _root;
        private readonly StackPanel _magnifierHost;
        private readonly Ellipse _magnifier;
        private readonly ImageBrush _magnifierBrush;
        private readonly TextBlock _hexText;
        private bool _pressed;
        private bool _closing;

        public MediaColor? PickedColor { get; private set; }

        public PickerWindow(Bitmap snapshot, BitmapSource snapshotSource, int virtualLeft, int virtualTop)
        {
            _snapshot = snapshot;
            _snapshotSource = snapshotSource;
            _virtualLeft = virtualLeft;
            _virtualTop = virtualTop;

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Cursor = Cursors.None;
            Left = SystemParameters.VirtualScreenLeft;
            Top = SystemParameters.VirtualScreenTop;
            Width = SystemParameters.VirtualScreenWidth;
            Height = SystemParameters.VirtualScreenHeight;

            _magnifierBrush = new ImageBrush { Stretch = Stretch.Fill };
            _magnifier = new Ellipse
            {
                Width = MagnifierSize,
                Height = MagnifierSize,
                Stroke = Brushes.White,
                StrokeThickness = 2,
                Fill = _magnifierBrush,
                IsHitTestVisible = false,
            };
            RenderOptions.SetBitmapScalingMode(_magnifier, BitmapScalingMode.NearestNeighbor);

            // 圆内居中十字：黑色粗线打底 + 白色细线，深浅背景都可见
            var crosshair = new Grid
            {
                Width = MagnifierSize,
                Height = MagnifierSize,
                IsHitTestVisible = false,
            };
            crosshair.Children.Add(new Rectangle
            {
                Width = 3,
                Height = 28,
                Fill = Brushes.Black,
                Opacity = 0.55,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            });
            crosshair.Children.Add(new Rectangle
            {
                Width = 28,
                Height = 3,
                Fill = Brushes.Black,
                Opacity = 0.55,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            });
            crosshair.Children.Add(new Rectangle
            {
                Width = 1,
                Height = 28,
                Fill = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            });
            crosshair.Children.Add(new Rectangle
            {
                Width = 28,
                Height = 1,
                Fill = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            });

            var magnifierVisual = new Grid
            {
                Width = MagnifierSize,
                Height = MagnifierSize,
                IsHitTestVisible = false,
            };
            magnifierVisual.Children.Add(_magnifier);
            magnifierVisual.Children.Add(crosshair);

            _hexText = new TextBlock
            {
                Foreground = Brushes.White,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            var hexBorder = new Border
            {
                Margin = new Thickness(0, 6, 0, 0),
                Padding = new Thickness(8, 2, 8, 2),
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(MediaColor.FromArgb(0xCC, 0, 0, 0)),
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = _hexText,
                IsHitTestVisible = false,
            };

            _magnifierHost = new StackPanel
            {
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
                Children = { magnifierVisual, hexBorder },
            };

            _root = new Canvas
            {
                // 整屏灰色遮罩；放大镜显示快照，不受遮罩影响
                Background = new SolidColorBrush(MediaColor.FromArgb(0x66, 0, 0, 0)),
                Cursor = Cursors.None,
                Focusable = true,
            };
            _root.Children.Add(_magnifierHost);
            Content = _root;

            _root.MouseMove += OnMouseMove;
            _root.MouseLeftButtonDown += OnLeftButtonDown;
            _root.MouseLeftButtonUp += OnLeftButtonUp;
            _root.MouseRightButtonDown += OnRightButtonDown;
            PreviewKeyDown += OnPreviewKeyDown;
            Loaded += (_, _) =>
            {
                Activate();
                _root.Focus();
                Keyboard.Focus(_root);
            };
        }

        private void OnMouseMove(object sender, MouseEventArgs e) => UpdateMagnifier(e.GetPosition(_root));

        private void OnLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _pressed = true;
            e.Handled = true;
            UpdateMagnifier(e.GetPosition(_root));
        }

        private void OnLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_pressed)
                return;
            _pressed = false;
            PickedColor = GetColorAtCursor();
            e.Handled = true;   // 抬起事件在吸管窗内消费完，不向任何下层窗口扩散
            Finish();
        }

        private void OnRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            Finish();
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Finish();
            }
        }

        private void UpdateMagnifier(Point position)
        {
            if (!GetCursorPos(out var cursor))
                return;

            int cx = Clamp(cursor.X - _virtualLeft, CropSize / 2, _snapshotSource.PixelWidth - CropSize / 2 - 1);
            int cy = Clamp(cursor.Y - _virtualTop, CropSize / 2, _snapshotSource.PixelHeight - CropSize / 2 - 1);

            var crop = new CroppedBitmap(_snapshotSource,
                new Int32Rect(cx - CropSize / 2, cy - CropSize / 2, CropSize, CropSize));
            crop.Freeze();
            _magnifierBrush.ImageSource = crop;

            var color = _snapshot.GetPixel(cx, cy);
            _hexText.Text = $"#{color.R:X2}{color.G:X2}{color.B:X2}";

            _magnifierHost.Visibility = Visibility.Visible;
            // 放大镜即光标：圆心对准指针，屏幕边缘允许圆被窗口裁切
            Canvas.SetLeft(_magnifierHost, position.X - MagnifierSize / 2);
            Canvas.SetTop(_magnifierHost, position.Y - MagnifierSize / 2);
        }

        private MediaColor? GetColorAtCursor()
        {
            if (!GetCursorPos(out var cursor))
                return null;
            int x = Clamp(cursor.X - _virtualLeft, 0, _snapshot.Width - 1);
            int y = Clamp(cursor.Y - _virtualTop, 0, _snapshot.Height - 1);
            var color = _snapshot.GetPixel(x, y);
            return MediaColor.FromRgb(color.R, color.G, color.B);
        }

        private void Finish()
        {
            if (_closing)
                return;
            _closing = true;
            // 不在当前鼠标/触摸事件处理中途同步销毁窗口（会残留输入/捕获状态，导致随后点击穿透），
            // 等本次输入事件完整处理完再关闭；Pick 的 DispatcherFrame 会继续泵消息直到 Closed。
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(Close));
        }

        private static int Clamp(int value, int min, int max) => value < min ? min : value > max ? max : value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);
}
