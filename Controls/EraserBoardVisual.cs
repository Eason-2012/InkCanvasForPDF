using System.Windows;
using System.Windows.Media;
using InkCanvasForPDF.Services;

namespace InkCanvasForPDF.Controls;

/// <summary>画布内黑板擦视觉对象（替代 GDI 位图光标）：固定 38×56 设计尺寸矢量绘制，
/// 通过单个 MatrixTransform 平滑缩放/定位到指针位置，直径变化只改矩阵、不重建位图、不触发布局。</summary>
public sealed class EraserBoardVisual : FrameworkElement
{
    public const double DesignWidth = 38.0;
    public const double DesignHeight = 56.0;

    private readonly MatrixTransform _transform = new();

    public EraserBoardVisual()
    {
        IsHitTestVisible = false;
        Focusable = false;
        SnapsToDevicePixels = false;
        Width = DesignWidth;
        Height = DesignHeight;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        RenderTransform = _transform;
        Visibility = Visibility.Collapsed;
    }

    /// <summary>更新位置与父容器本地单位下的擦除宽度（可见外缘 = 擦除矩形）。</summary>
    public void Update(Point center, double widthInParent)
    {
        if (!double.IsFinite(center.X) || !double.IsFinite(center.Y)
            || !double.IsFinite(widthInParent) || widthInParent <= 0.0)
        {
            Hide();
            return;
        }
        double scale = widthInParent / DesignWidth;
        _transform.Matrix = new Matrix(scale, 0.0, 0.0, scale,
            center.X - DesignWidth * 0.5 * scale,
            center.Y - DesignHeight * 0.5 * scale);
        if (Visibility != Visibility.Visible)
            Visibility = Visibility.Visible;
    }

    public void Hide()
    {
        if (Visibility != Visibility.Collapsed)
            Visibility = Visibility.Collapsed;
    }

    protected override Size MeasureOverride(Size availableSize)
        => new(DesignWidth, DesignHeight);

    protected override void OnRender(DrawingContext drawingContext)
    {
        InkCircleCursor.DrawEraserBoard(drawingContext, new Rect(0.0, 0.0, DesignWidth, DesignHeight));
    }
}
