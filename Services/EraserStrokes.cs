using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;

namespace InkCanvasForPDF.Services;

/// <summary>手动橡皮的共享擦除工具（PDF 批注侧与画板共用）：
/// 面积擦 = 沿路径插值后 StrokeCollection.Erase（38:56 黑板擦矩形，与手掌/智能擦同款）；
/// 墨迹擦 = 沿路径插值逐点 HitTest（5×5 椭圆，与原生墨迹擦形状一致）并整笔移除。</summary>
public static class EraserStrokes
{
    /// <summary>沿 a→b 按擦除洞宽插值取点，交给 StrokeCollection.Erase 做面积擦。
    /// 插值步长取洞宽的 1/3，保证快速拖动不留缝；a==b 时取单点（按下即擦）。</summary>
    public static void EraseAreaSegment(InkCanvas canvas, Point a, Point b, double widthPage)
    {
        if (canvas.Strokes.Count == 0)
            return;
        double size = Math.Max(1.0, widthPage);
        var shape = new RectangleStylusShape(size, InkCircleCursor.EraserBoardHeight(size));
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        int steps = Math.Max(1, (int)Math.Ceiling(dist / Math.Max(1.0, size / 3.0)));
        var points = new List<Point>(steps);
        if (dist <= 0.0001)
        {
            points.Add(a);
        }
        else
        {
            for (int i = 1; i <= steps; i++)
                points.Add(new Point(a.X + dx * i / steps, a.Y + dy * i / steps));
        }
        try { canvas.Strokes.Erase(points, shape); }
        catch { }   // 集合在途变化（翻页/卸载/撤销等）不阻断主流程
    }

    /// <summary>墨迹擦（整笔擦）：沿 a→b 按步长插值取点，逐点用 5×5 椭圆命中笔画并整笔移除。
    /// 命中集合去重、移除前校验成员资格，防并发擦除抛异常；a==b 时只测单点。</summary>
    public static void EraseStrokeSegment(InkCanvas canvas, Point a, Point b, double stepPage = 2.0)
    {
        if (canvas.Strokes.Count == 0)
            return;
        stepPage = Math.Max(1.0, stepPage);
        var shape = new EllipseStylusShape(5, 5);
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        int steps = Math.Max(1, (int)Math.Ceiling(dist / stepPage));
        var points = new List<Point>(steps);
        if (dist <= 0.0001)
        {
            points.Add(a);
        }
        else
        {
            for (int i = 1; i <= steps; i++)
                points.Add(new Point(a.X + dx * i / steps, a.Y + dy * i / steps));
        }
        HashSet<Stroke>? hits = null;
        foreach (Point p in points)
        {
            StrokeCollection hit;
            try { hit = canvas.Strokes.HitTest(new[] { p }, shape); }
            catch { continue; }
            if (hit.Count == 0)
                continue;
            hits ??= new HashSet<Stroke>();
            foreach (Stroke s in hit)
                hits.Add(s);
        }
        if (hits == null || hits.Count == 0)
            return;
        foreach (Stroke s in hits)
        {
            if (!canvas.Strokes.Contains(s))
                continue;
            try { canvas.Strokes.Remove(s); }
            catch { }
        }
    }
}
