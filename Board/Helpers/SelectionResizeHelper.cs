#nullable disable warnings

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Media;
using System.Windows.Shapes;
using WpfCanvas = System.Windows.Controls.Canvas;   // 规避与 InkCanvasForPDF.Board.Canvas（设置模型类）重名

namespace InkCanvasForPDF.Board.Helpers
{
    /// <summary>选区缩放手柄方位：四角 + 四边中点 + None。</summary>
    public enum SelectionResizeHandle
    {
        None,
        TopLeft,
        TopCenter,
        TopRight,
        MiddleLeft,
        MiddleRight,
        BottomLeft,
        BottomCenter,
        BottomRight
    }

    /// <summary>选择工具缩放的纯数学/几何辅助（PDF 与画板共用）：
    /// 选区边界（笔画 + 图片视觉包围盒）、手柄命中判定、单帧缩放矩阵（边自由单轴 / 角等比投影）、
    /// 图片以画布锚点精确变换。不依赖 InkCanvas.GetSelectionBounds（对带 RenderTransform 的选中元素边界不可靠）。</summary>
    public static class SelectionResizeHelper
    {
        // 屏幕 DIP 常量（页面坐标尺寸 = 屏幕尺寸 ÷ 显示倍率，保证手柄屏幕大小恒定）
        public const double HandleCornerSize = 8;     // 四角白色小方块边长
        public const double EdgeHandleLong = 12;      // 四边中点短条沿边长度
        public const double EdgeHandleThick = 4;      // 四边中点短条垂直边厚度
        public const double BorderThickness = 1;      // 选区框线宽
        public const double HitSlop = 7;              // 手柄中心命中半径

        public static bool IsCorner(SelectionResizeHandle handle)
            => handle == SelectionResizeHandle.TopLeft || handle == SelectionResizeHandle.TopRight
            || handle == SelectionResizeHandle.BottomLeft || handle == SelectionResizeHandle.BottomRight;

        /// <summary>选区边界：选中笔画 bounds ∪ 选中图片（含 RenderTransform）的视觉包围盒。</summary>
        public static Rect GetSelectionBounds(InkCanvas canvas)
        {
            Rect bounds = Rect.Empty;
            StrokeCollection strokes = canvas.GetSelectedStrokes();
            if (strokes.Count > 0)
                bounds = strokes.GetBounds();
            foreach (Image image in InkCanvasImageHelper.GetSelectedImages(canvas))
                bounds.Union(GetImageCanvasBounds(image));
            return bounds;
        }

        private static Rect GetImageCanvasBounds(Image image)
        {
            double w = image.ActualWidth > 0 ? image.ActualWidth : (double.IsNaN(image.Width) ? 0 : image.Width);
            double h = image.ActualHeight > 0 ? image.ActualHeight : (double.IsNaN(image.Height) ? 0 : image.Height);
            if (w <= 0 || h <= 0) return Rect.Empty;

            double left = InkCanvas.GetLeft(image);
            double top = InkCanvas.GetTop(image);
            if (double.IsNaN(left)) left = 0;
            if (double.IsNaN(top)) top = 0;

            Matrix m = image.RenderTransform is Transform t ? t.Value : Matrix.Identity;
            Point[] corners =
            {
                new Point(0, 0), new Point(w, 0), new Point(0, h), new Point(w, h)
            };
            Rect bounds = Rect.Empty;
            foreach (Point corner in corners)
            {
                Point p = m.Transform(corner);
                bounds.Union(new Point(p.X + left, p.Y + top));
            }
            return bounds;
        }

        /// <summary>手柄命中：先四角后四边；命中区按屏幕尺寸经 scale（页面坐标→屏幕 DIP 倍率）换算。</summary>
        public static SelectionResizeHandle HitTest(Point p, Rect bounds, double scale)
        {
            if (bounds.IsEmpty || bounds.Width < 0 || bounds.Height < 0)
                return SelectionResizeHandle.None;

            double unit = 1.0 / Math.Max(0.01, scale);
            double hit = HitSlop * unit;
            double cx = (bounds.Left + bounds.Right) / 2;
            double cy = (bounds.Top + bounds.Bottom) / 2;

            if (Near(p, new Point(bounds.Left, bounds.Top), hit)) return SelectionResizeHandle.TopLeft;
            if (Near(p, new Point(bounds.Right, bounds.Top), hit)) return SelectionResizeHandle.TopRight;
            if (Near(p, new Point(bounds.Left, bounds.Bottom), hit)) return SelectionResizeHandle.BottomLeft;
            if (Near(p, new Point(bounds.Right, bounds.Bottom), hit)) return SelectionResizeHandle.BottomRight;

            double edgeHalf = (EdgeHandleLong / 2 + 2) * unit;
            if (Math.Abs(p.X - cx) <= edgeHalf && Math.Abs(p.Y - bounds.Top) <= hit) return SelectionResizeHandle.TopCenter;
            if (Math.Abs(p.X - cx) <= edgeHalf && Math.Abs(p.Y - bounds.Bottom) <= hit) return SelectionResizeHandle.BottomCenter;
            if (Math.Abs(p.Y - cy) <= edgeHalf && Math.Abs(p.X - bounds.Left) <= hit) return SelectionResizeHandle.MiddleLeft;
            if (Math.Abs(p.Y - cy) <= edgeHalf && Math.Abs(p.X - bounds.Right) <= hit) return SelectionResizeHandle.MiddleRight;
            return SelectionResizeHandle.None;
        }

        private static bool Near(Point p, Point c, double half)
            => Math.Abs(p.X - c.X) <= half && Math.Abs(p.Y - c.Y) <= half;

        /// <summary>按一帧指针增量生成缩放矩阵。
        /// 边手柄：只缩单轴（另一轴 1），锚点为对边；角手柄：等比缩放，锚点为对角，
        /// 比例取指针位移在"锚点→被拖角"对角线方向上的投影（s = 1 + delta·oldVec / (W²+H²)）。
        /// 比例夹紧到 minSize/边长（不翻转、不穿过锚点）。</summary>
        public static bool TryBuildStep(SelectionResizeHandle handle, Rect bounds, Vector delta,
            double minSize, out Matrix matrix, out double scaleX, out double scaleY)
        {
            matrix = new Matrix();
            scaleX = 1;
            scaleY = 1;
            if (handle == SelectionResizeHandle.None || bounds.IsEmpty) return false;

            double w = bounds.Width;
            double h = bounds.Height;
            if (w <= 0 || h <= 0) return false;

            double anchorX = bounds.Left, anchorY = bounds.Top;
            double sx = 1, sy = 1;

            switch (handle)
            {
                case SelectionResizeHandle.MiddleRight:
                    sx = Math.Max((w + delta.X) / w, minSize / w);
                    anchorX = bounds.Left;
                    break;
                case SelectionResizeHandle.MiddleLeft:
                    sx = Math.Max((w - delta.X) / w, minSize / w);
                    anchorX = bounds.Right;
                    break;
                case SelectionResizeHandle.BottomCenter:
                    sy = Math.Max((h + delta.Y) / h, minSize / h);
                    anchorY = bounds.Top;
                    break;
                case SelectionResizeHandle.TopCenter:
                    sy = Math.Max((h - delta.Y) / h, minSize / h);
                    anchorY = bounds.Bottom;
                    break;
                case SelectionResizeHandle.TopLeft:
                case SelectionResizeHandle.TopRight:
                case SelectionResizeHandle.BottomLeft:
                case SelectionResizeHandle.BottomRight:
                {
                    double vx, vy;
                    switch (handle)
                    {
                        case SelectionResizeHandle.TopLeft:
                            vx = -w; vy = -h; anchorX = bounds.Right; anchorY = bounds.Bottom; break;
                        case SelectionResizeHandle.TopRight:
                            vx = w; vy = -h; anchorX = bounds.Left; anchorY = bounds.Bottom; break;
                        case SelectionResizeHandle.BottomLeft:
                            vx = -w; vy = h; anchorX = bounds.Right; anchorY = bounds.Top; break;
                        default: // BottomRight
                            vx = w; vy = h; anchorX = bounds.Left; anchorY = bounds.Top; break;
                    }
                    double denom = vx * vx + vy * vy;
                    double s = 1 + (delta.X * vx + delta.Y * vy) / denom;
                    s = Math.Max(s, minSize / Math.Min(w, h));
                    sx = sy = s;
                    break;
                }
                default:
                    return false;
            }

            if (Math.Abs(sx - 1) < 1e-6 && Math.Abs(sy - 1) < 1e-6) return false;

            Matrix m = new Matrix();
            m.ScaleAt(sx, sy, anchorX, anchorY);
            matrix = m;
            scaleX = sx;
            scaleY = sy;
            return true;
        }

        /// <summary>图片以画布锚点为基准的精确变换（矩阵 canvasMatrix 为画布坐标系仿射）：
        /// 布局位置 Left/Top 只经矩阵线性部分变换（offset' = L·offset，不含矩阵平移 OffsetX/OffsetY），
        /// 完整矩阵追加到 RenderTransform（本地坐标空间）末尾（R' = R·M）。
        /// 行向量约定下全局显示点 = offset + p·R，合成后 显示点' = M(显示点)：
        /// offset' + R'(p) = L·offset + L·R(p) + t = M(offset + R(p))。</summary>
        public static void ApplyImageCanvasTransform(Image image, Matrix canvasMatrix)
        {
            double left = InkCanvas.GetLeft(image);
            double top = InkCanvas.GetTop(image);
            if (double.IsNaN(left)) left = 0;
            if (double.IsNaN(top)) top = 0;
            // 只应用矩阵线性部分：offset' = L·offset（若误用 Transform 全量会多加矩阵平移，逐帧漂移飞走）
            double newLeft = left * canvasMatrix.M11 + top * canvasMatrix.M21;
            double newTop = left * canvasMatrix.M12 + top * canvasMatrix.M22;
            InkCanvas.SetLeft(image, newLeft);
            InkCanvas.SetTop(image, newTop);

            TransformGroup group = image.RenderTransform as TransformGroup;
            if (group == null)
            {
                group = new TransformGroup();
                image.RenderTransform = group;
            }
            group.Children.Add(new MatrixTransform(canvasMatrix));
        }

        private static readonly ConditionalWeakTable<InkCanvas, object> NativeSelectionAdornerHidden = new();

        /// <summary>隐藏 WPF InkCanvas 内建的 InkCanvasSelectionAdorner（8 个原生选区手柄），
        /// 避免与我们的缩放手柄双套并存。只置 Opacity=0，不动其 Visibility 绑定与内部逻辑；每画布只做一次。</summary>
        public static void HideNativeSelectionAdorner(InkCanvas canvas)
        {
            if (NativeSelectionAdornerHidden.TryGetValue(canvas, out _)) return;
            try
            {
                PropertyInfo prop = typeof(InkCanvas).GetProperty("SelectionAdorner",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                object adorner = prop?.GetValue(canvas);
                if (adorner is UIElement element)
                {
                    element.Opacity = 0;
                    NativeSelectionAdornerHidden.Add(canvas, new object());
                }
            }
            catch { }
        }
    }

    /// <summary>选区缩放手柄视觉层：挂在遮罩同级兄弟 Canvas 上（Canvas.Tag 缓存实例），
    /// 内容由代码构造（选区框 + 8 个手柄），显隐由 XAML 绑定遮罩 Visibility 控制。</summary>
    public sealed class SelectionResizeAdorner
    {
        private readonly WpfCanvas _host;
        private readonly Border _frame;
        private readonly Dictionary<SelectionResizeHandle, Rectangle> _handles = new Dictionary<SelectionResizeHandle, Rectangle>();
        private Rect _bounds = Rect.Empty;
        private double _scale = 1.0;

        public static SelectionResizeAdorner GetOrCreate(WpfCanvas host)
        {
            if (host.Tag is SelectionResizeAdorner existing) return existing;
            var adorner = new SelectionResizeAdorner(host);
            host.Tag = adorner;
            return adorner;
        }

        private SelectionResizeAdorner(WpfCanvas host)
        {
            _host = host;

            _frame = new Border { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
            _frame.SetResourceReference(Border.BorderBrushProperty,
                iNKORE.UI.WPF.Modern.ThemeKeys.AccentFillColorDefaultBrushKey);
            host.Children.Add(_frame);

            SelectionResizeHandle[] all =
            {
                SelectionResizeHandle.TopLeft, SelectionResizeHandle.TopCenter, SelectionResizeHandle.TopRight,
                SelectionResizeHandle.MiddleLeft, SelectionResizeHandle.MiddleRight,
                SelectionResizeHandle.BottomLeft, SelectionResizeHandle.BottomCenter, SelectionResizeHandle.BottomRight
            };
            foreach (SelectionResizeHandle handle in all)
            {
                var rect = new Rectangle { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
                if (SelectionResizeHelper.IsCorner(handle))
                {
                    rect.Fill = Brushes.White;
                    rect.SetResourceReference(Shape.StrokeProperty,
                        iNKORE.UI.WPF.Modern.ThemeKeys.AccentFillColorDefaultBrushKey);
                }
                else
                {
                    rect.SetResourceReference(Shape.FillProperty,
                        iNKORE.UI.WPF.Modern.ThemeKeys.AccentFillColorDefaultBrushKey);
                }
                host.Children.Add(rect);
                _handles[handle] = rect;
            }
        }

        /// <summary>按选区边界与显示倍率重排框/手柄（屏幕尺寸恒定：页面坐标尺寸 = 屏幕常量 ÷ scale）。
        /// 传 Rect.Empty 隐藏全部子元素（如克隆模式）。</summary>
        public void Update(Rect bounds, double scale)
        {
            _bounds = bounds;
            _scale = Math.Max(0.01, scale);
            if (bounds.IsEmpty || bounds.Width < 0 || bounds.Height < 0)
            {
                foreach (UIElement child in _host.Children)
                    child.Visibility = Visibility.Collapsed;
                return;
            }

            double unit = 1.0 / _scale;
            double cx = (bounds.Left + bounds.Right) / 2;
            double cy = (bounds.Top + bounds.Bottom) / 2;

            _frame.Visibility = Visibility.Visible;
            _frame.Width = bounds.Width;
            _frame.Height = bounds.Height;
            _frame.BorderThickness = new Thickness(SelectionResizeHelper.BorderThickness * unit);
            WpfCanvas.SetLeft(_frame, bounds.Left);
            WpfCanvas.SetTop(_frame, bounds.Top);

            double corner = SelectionResizeHelper.HandleCornerSize * unit;
            double edgeLong = SelectionResizeHelper.EdgeHandleLong * unit;
            double edgeThick = SelectionResizeHelper.EdgeHandleThick * unit;

            Place(SelectionResizeHandle.TopLeft, bounds.Left, bounds.Top, corner, corner, unit);
            Place(SelectionResizeHandle.TopCenter, cx, bounds.Top, edgeLong, edgeThick, unit);
            Place(SelectionResizeHandle.TopRight, bounds.Right, bounds.Top, corner, corner, unit);
            Place(SelectionResizeHandle.MiddleLeft, bounds.Left, cy, edgeThick, edgeLong, unit);
            Place(SelectionResizeHandle.MiddleRight, bounds.Right, cy, edgeThick, edgeLong, unit);
            Place(SelectionResizeHandle.BottomLeft, bounds.Left, bounds.Bottom, corner, corner, unit);
            Place(SelectionResizeHandle.BottomCenter, cx, bounds.Bottom, edgeLong, edgeThick, unit);
            Place(SelectionResizeHandle.BottomRight, bounds.Right, bounds.Bottom, corner, corner, unit);
        }

        private void Place(SelectionResizeHandle handle, double cx, double cy, double w, double h, double unit)
        {
            if (!_handles.TryGetValue(handle, out Rectangle rect)) return;
            rect.Visibility = Visibility.Visible;
            rect.Width = w;
            rect.Height = h;
            WpfCanvas.SetLeft(rect, cx - w / 2);
            WpfCanvas.SetTop(rect, cy - h / 2);
            if (SelectionResizeHelper.IsCorner(handle))
            {
                rect.StrokeThickness = unit;
                rect.RadiusX = rect.RadiusY = 1.5 * unit;
            }
        }

        /// <summary>按当前边界/倍率做手柄命中（与视觉同一套公式）。</summary>
        public SelectionResizeHandle HitTest(Point canvasPoint)
            => SelectionResizeHelper.HitTest(canvasPoint, _bounds, _scale);
    }
}
