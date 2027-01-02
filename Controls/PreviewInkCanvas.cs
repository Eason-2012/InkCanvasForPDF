using System.Windows;
using System.Windows.Controls;

namespace InkCanvasForPDF.Controls;

/// <summary>墨迹预览专用 InkCanvas：Measure 忽略笔迹边界（期望宽度恒为 0），
/// 宽度完全由父级拉伸分配；既避免粗笔迹撑大预览/弹窗宽度，也保证各笔型预览等宽。</summary>
public class PreviewInkCanvas : InkCanvas
{
    protected override Size MeasureOverride(Size constraint)
    {
        Size size = base.MeasureOverride(constraint);
        return new Size(0, size.Height);
    }
}
