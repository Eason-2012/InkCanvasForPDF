using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace InkCanvasForPDF.Services.UInk;

/// <summary>UInk 坐标映射（canvas → 本地目标坐标）：支持逐轴缩放/平移（适配不同 PDF 页面尺寸）与等比 viewport 映射。</summary>
public readonly struct UInkViewportTransform
{
    public readonly double Ax, Bx, Ay, By, Len;
    public UInkViewportTransform(double ax, double bx, double ay, double by, double len)
    {
        Ax = ax; Bx = bx; Ay = ay; By = by; Len = len;
    }

    public static UInkViewportTransform Identity => new(1, 0, 1, 0, 1);

    /// <summary>viewport 映射 device = (canvas - vp) * scale。</summary>
    public static UInkViewportTransform FromViewport(UInkViewport? vp)
    {
        if (vp == null) return Identity;
        double s = double.IsFinite(vp.Scale) && vp.Scale > 0 ? vp.Scale : 1;
        double x = double.IsFinite(vp.X) ? vp.X : 0;
        double y = double.IsFinite(vp.Y) ? vp.Y : 0;
        return new UInkViewportTransform(s, -x * s, s, -y * s, s);
    }

    /// <summary>把源矩形（canvas 坐标）映射到目标矩形（如 PDF 页面内容像素空间，逐轴归一化）。</summary>
    public static UInkViewportTransform FromRectMap(double srcX, double srcY, double srcW, double srcH,
        double dstX, double dstY, double dstW, double dstH)
    {
        if (!(srcW > 0) || !(srcH > 0) || !(dstW > 0) || !(dstH > 0)) return Identity;
        double sx = dstW / srcW, sy = dstH / srcH;
        if (!double.IsFinite(sx) || !double.IsFinite(sy) || sx <= 0 || sy <= 0) return Identity;
        return new UInkViewportTransform(sx, dstX - srcX * sx, sy, dstY - srcY * sy, Math.Sqrt(sx * sy));
    }

    public double MapX(double canvasX) => Ax * canvasX + Bx;
    public double MapY(double canvasY) => Ay * canvasY + By;
    public double Length(double canvasLength) => canvasLength * Len;
}

/// <summary>WPF Stroke / Shape / Media 与 UInk 块的互相转换（参考 community UInkConversion.cs）。
/// 本应用墨迹坐标单位：PDF 端 = 页内容像素，画板端 = WPF DIP；导入把 device 坐标直接作为本地坐标。</summary>
public static class UInkConvert
{
    /// <summary>毛笔斜椭圆笔尖私有字段（extra）：值 "{squash:R};{angleDeg:R}"，标准字段仍按圆形笔尖回退。</summary>
    public const string EllipseNibExtraKey = "icfp:ellipse/v1";

    // ══════════════════════════════════════════════════════════
    // Stroke → UInk Ink
    // ══════════════════════════════════════════════════════════

    public static UInkInk? StrokeToInk(Stroke stroke, Action<string>? note = null)
    {
        var da = stroke.DrawingAttributes;
        bool isHighlighter = da.IsHighlighter;
        bool rectangle = da.StylusTip == StylusTip.Rectangle;
        var transform = da.StylusTipTransform;
        double w = da.Width, h = da.Height;
        double det = Math.Abs(transform.M11 * transform.M22 - transform.M12 * transform.M21);
        UInkNib? nib = null;
        string? ellipseExtra = null;
        double diameter;
        if (rectangle)
        {
            double aspect = h > 0 ? w / h : 1;
            if (!double.IsFinite(aspect) || aspect <= 0) aspect = isHighlighter ? 0.125 : 1;
            nib = new UInkNib { Shape = 1, Aspect = (float)aspect, Orientation = 0 };
            diameter = h;   // 矩形笔尖：width 是笔尖高度（INK-5 / nib 笔尖尺寸）
        }
        else
        {
            // 椭圆（含毛笔斜椭圆笔尖）：等面积等效直径
            diameter = Math.Sqrt(Math.Abs(w * h * det));
            if (!transform.IsIdentity && det > 0)
            {
                double sx = Math.Sqrt(transform.M11 * transform.M11 + transform.M12 * transform.M12);
                double angle = Math.Atan2(transform.M12, transform.M11) * 180.0 / Math.PI;
                if (double.IsFinite(sx) && sx > 0 && double.IsFinite(angle))
                    ellipseExtra = string.Create(CultureInfo.InvariantCulture, $"{sx:R};{angle:R}");
            }
        }
        if (!double.IsFinite(diameter) || diameter <= 0) return null;

        var ink = new UInkInk
        {
            InkType = isHighlighter ? (int)UInkInkType.Highlighter : (int)UInkInkType.Pen,
            Color = new UInkColor { Fallback = RgbOf(da.Color) },
            Opacity = Math.Clamp(da.Color.A / 255f, 0f, 1f),
            Texture = 0,
            Nib = nib
        };
        if (ellipseExtra != null)
            ink.Extra = new Dictionary<string, string> { [EllipseNibExtraKey] = ellipseExtra };

        StylusPointCollection pts = da.FitToCurve ? stroke.GetBezierStylusPoints() : stroke.StylusPoints;
        if (pts == null || pts.Count == 0) return null;
        var list = new List<UInkPoint>(pts.Count);
        double prevX = 0, prevY = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[i];
            double x = p.X, y = p.Y;
            float pressure = p.PressureFactor;
            if (!float.IsFinite(pressure)) pressure = 0.5f;
            pressure = Math.Clamp(pressure, 0f, 1f);
            float q = da.IgnorePressure ? 1f : 0.25f + 1.5f * pressure;
            double width = q * diameter;
            if (!double.IsFinite(width) || width <= 0) width = diameter;
            float dx = (float)(x - prevX), dy = (float)(y - prevY);
            if (!float.IsFinite(dx) || !float.IsFinite(dy) || !float.IsFinite((float)width))
            {
                note?.Invoke("INK-geometry-nonfinite");
                return null;
            }
            list.Add(new UInkPoint(dx, dy, (float)width));
            prevX = x;
            prevY = y;
        }
        ink.Points = list.ToArray();
        return ink;
    }

    // ══════════════════════════════════════════════════════════
    // UInk Ink → Stroke
    // ══════════════════════════════════════════════════════════

    public static Stroke? InkToStroke(UInkInk ink, UInkViewportTransform vp, Action<string>? note = null)
    {
        if (ink.InkType == (int)UInkInkType.Erase)
        {
            note?.Invoke("INK-11");   // 未实现 Inkeys 附加级：跳过 Erase Ink
            return null;
        }
        if (ink.Points == null || ink.Points.Length == 0) return null;
        bool advanced = ink.InkType == (int)UInkInkType.AdvancedHighlighter;
        if (advanced) note?.Invoke("INK-12");
        if (ink.InkType != 1 && ink.InkType != 2 && ink.InkType != 3) note?.Invoke("INK-13");
        bool highlighter = ink.InkType == 2 || ink.InkType == 3;
        if (ink.Texture != 0) note?.Invoke("INK-14");
        if (ink.Color?.Components != null) note?.Invoke("COLOR-2");

        bool rectangle = false;
        double aspect = 1.0;
        if (ink.Nib != null && ink.Nib.Shape == 1)
        {
            if (!ink.Nib.Aspect.HasValue || !float.IsFinite(ink.Nib.Aspect.Value) || ink.Nib.Aspect.Value <= 0)
            {
                note?.Invoke("NIB-6");
            }
            else
            {
                rectangle = true;
                aspect = ink.Nib.Aspect.Value;
                if (ink.Nib.Orientation == 1) note?.Invoke("nibDirectionApprox");
            }
        }
        else if (ink.Nib != null && ink.Nib.Shape != 0)
        {
            note?.Invoke("NIB-7");
        }
        if (!rectangle && ink.Cap.GetValueOrDefault() != 0) note?.Invoke("capApprox");

        bool ellipseNib = false;
        double squash = 1.0, angle = 0;
        if (!rectangle && ink.Extra != null &&
            ink.Extra.TryGetValue(EllipseNibExtraKey, out var ellipseText) &&
            TryParseEllipseNib(ellipseText, out squash, out angle))
        {
            ellipseNib = true;
        }

        double min = double.MaxValue, max = 0;
        foreach (var p in ink.Points)
        {
            if (!float.IsFinite(p.Width) || p.Width <= 0) return null;
            if (p.Width < min) min = p.Width;
            if (p.Width > max) max = p.Width;
        }
        bool constant = min == max;
        double maxDip = vp.Length(max);
        if (!double.IsFinite(maxDip) || maxDip <= 0) return null;
        double minDip = vp.Length(min);

        // 基准宽度选择（参考 community InkToStroke：保证压力反算落在 0.25..1.75）
        double basis = constant ? maxDip : maxDip / 1.75;
        if (!constant)
        {
            double pressureMax = minDip * 4 * (1 + 1e-6);
            if (basis > pressureMax && pressureMax > 0) basis = Math.Max(pressureMax, maxDip / 1.75);
        }

        double sqrtS = ellipseNib ? Math.Sqrt(squash) : 1.0;
        double tipMin, tipMax;
        if (rectangle)
        {
            tipMin = Math.Max(DrawingAttributes.MinHeight, DrawingAttributes.MinWidth / aspect);
            tipMax = Math.Min(DrawingAttributes.MaxHeight, DrawingAttributes.MaxWidth / aspect);
        }
        else if (ellipseNib)
        {
            double hMin = Math.Max(DrawingAttributes.MinHeight, DrawingAttributes.MinWidth);
            double hMax = Math.Min(DrawingAttributes.MaxHeight, DrawingAttributes.MaxWidth);
            tipMin = hMin * sqrtS;
            tipMax = hMax * sqrtS;
        }
        else
        {
            tipMin = Math.Max(DrawingAttributes.MinWidth, DrawingAttributes.MinHeight);
            tipMax = Math.Min(DrawingAttributes.MaxWidth, DrawingAttributes.MaxHeight);
        }
        if (tipMin > tipMax)
        {
            note?.Invoke("tipSizeApprox");
            (tipMin, tipMax) = (Math.Min(tipMin, tipMax), Math.Max(tipMin, tipMax));
        }
        basis = Math.Clamp(basis, tipMin, tipMax);

        var da = new DrawingAttributes
        {
            IgnorePressure = constant,
            FitToCurve = false,
            IsHighlighter = highlighter,
            Color = BlockColor(ink.Color, ink.Opacity),
            StylusTip = StylusTip.Ellipse,
            StylusTipTransform = Matrix.Identity
        };
        if (rectangle)
        {
            da.StylusTip = StylusTip.Rectangle;
            da.Height = Math.Clamp(basis, DrawingAttributes.MinHeight, DrawingAttributes.MaxHeight);
            da.Width = Math.Clamp(basis * aspect, DrawingAttributes.MinWidth, DrawingAttributes.MaxWidth);
            basis = da.Height;
        }
        else if (ellipseNib)
        {
            double h = basis / sqrtS;
            h = Math.Clamp(h, Math.Max(DrawingAttributes.MinWidth, DrawingAttributes.MinHeight),
                Math.Min(DrawingAttributes.MaxWidth, DrawingAttributes.MaxHeight));
            da.StylusTip = StylusTip.Ellipse;
            da.Width = h;
            da.Height = h;
            Matrix tip = Matrix.Identity;
            tip.Scale(squash, 1.0);
            tip.Rotate(angle);
            da.StylusTipTransform = tip;
            basis = h * sqrtS;
        }
        else
        {
            double d = Math.Clamp(basis, Math.Max(DrawingAttributes.MinWidth, DrawingAttributes.MinHeight),
                Math.Min(DrawingAttributes.MaxWidth, DrawingAttributes.MaxHeight));
            da.StylusTip = StylusTip.Ellipse;
            da.Width = d;
            da.Height = d;
            basis = d;
        }
        if (!(basis > 0)) return null;

        double cx = 0, cy = 0;
        var sps = new StylusPointCollection(ink.Points.Length);
        foreach (var p in ink.Points)
        {
            // INK-4：位移按 double 累加，再经 viewport 映射到 device 坐标（本应用直接作为本地坐标）
            cx += p.X;
            cy += p.Y;
            double x = vp.MapX(cx), y = vp.MapY(cy);
            if (!(x >= StylusPoint.MinXY && x <= StylusPoint.MaxXY && y >= StylusPoint.MinXY && y <= StylusPoint.MaxXY))
            {
                note?.Invoke("coordinateRange");
                return null;
            }
            double widthDip = vp.Length(p.Width);
            float pressure = constant ? 0.5f : (float)Math.Clamp((widthDip / basis - 0.25) / 1.5, 0, 1);
            sps.Add(new StylusPoint(x, y, pressure));
        }
        return new Stroke(sps, da);
    }

    private static bool TryParseEllipseNib(string text, out double squash, out double angle)
    {
        squash = 0;
        angle = 0;
        var parts = text.Split(';');
        if (parts.Length != 2) return false;
        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out squash)) return false;
        if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out angle)) return false;
        if (!double.IsFinite(squash) || !double.IsFinite(angle)) return false;
        if (!(squash > 0) || squash > 1.0 + 1e-6) return false;
        squash = Math.Min(squash, 1.0);
        return true;
    }

    // ══════════════════════════════════════════════════════════
    // UInk Shape → WPF Strokes（描边/虚线/箭头/圆角；填充以轮廓近似）
    // ══════════════════════════════════════════════════════════

    public static StrokeCollection? ShapeToStrokes(UInkShape shape, UInkViewportTransform vp, Action<string>? note = null)
    {
        if (shape.Geometry == null) return null;
        var outline = ComputeShapeOutline(shape);
        if (outline.Count < 2) return null;

        UInkStroke? st = shape.Stroke;
        UInkFill? fill = shape.Fill;
        if (st == null && fill == null) return null;

        uint rgb;
        float opacity;
        double width;
        if (st != null)
        {
            rgb = st.Color?.Fallback ?? 0;
            opacity = st.Opacity;
            width = vp.Length(st.Width);
            if (fill != null) note?.Invoke("shapeFillApprox");
        }
        else
        {
            rgb = fill!.Color?.Fallback ?? 0;
            opacity = fill.Opacity;
            width = vp.Length(4);
            note?.Invoke("shapeFillApprox");
        }
        if (st?.Color?.Components != null || fill?.Color?.Components != null) note?.Invoke("COLOR-2");
        if (!double.IsFinite(width) || width <= 0) width = 2;
        double wClamped = Math.Clamp(width, DrawingAttributes.MinWidth, DrawingAttributes.MaxWidth);
        if (Math.Abs(wClamped - width) > 1e-9) note?.Invoke("tipSizeApprox");

        var pts = new List<(double x, double y)>(outline.Count);
        foreach (var p in outline)
        {
            double x = vp.MapX(p.x), y = vp.MapY(p.y);
            if (!(x >= StylusPoint.MinXY && x <= StylusPoint.MaxXY && y >= StylusPoint.MinXY && y <= StylusPoint.MaxXY))
            {
                note?.Invoke("coordinateRange");
                return null;
            }
            pts.Add((x, y));
        }

        var da = new DrawingAttributes
        {
            Color = BlockColorRgb(rgb, opacity),
            Width = wClamped,
            Height = wClamped,
            IgnorePressure = true,
            FitToCurve = false,
            StylusTip = StylusTip.Ellipse,
            StylusTipTransform = Matrix.Identity
        };
        var result = new StrokeCollection();
        bool closed = shape.ShapeType != (int)UInkShapeType.Line && shape.ShapeType != (int)UInkShapeType.Polyline;

        bool hasDash = st?.DashArray is { Count: > 0 } &&
                       st.DashArray.Count % 2 == 0 &&
                       st.DashArray.TrueForAll(v => float.IsFinite(v) && v >= 0) &&
                       st.DashArray.Exists(v => v > 0);
        if (st?.DashArray is { Count: > 0 } && !hasDash) note?.Invoke("SHAPE-7");
        if (hasDash)
        {
            float dashOffset = st!.DashOffset ?? 0f;
            if (!float.IsFinite(dashOffset)) dashOffset = 0f;
            AddDashedStrokes(result, pts, st.DashArray!, dashOffset, st.LineCap ?? 0, da);
        }
        else
        {
            result.Add(MakePolylineStroke(pts, da));
        }

        if (st != null)
        {
            if (!closed)
            {
                if (st.StartMarker == 1) AddArrowHead(result, pts, atStart: true, da, wClamped);
                if (st.EndMarker == 1) AddArrowHead(result, pts, atStart: false, da, wClamped);
                if (st.StartMarker is > 1 || st.EndMarker is > 1) note?.Invoke("SHAPE-21");
            }
            else if (st.StartMarker.HasValue || st.EndMarker.HasValue)
            {
                note?.Invoke("SHAPE-9");
            }
        }
        return result.Count > 0 ? result : null;
    }

    private static List<(double x, double y)> ComputeShapeOutline(UInkShape shape)
    {
        var pts = new List<(double x, double y)>();
        switch ((UInkShapeType)shape.ShapeType)
        {
            case UInkShapeType.Line:
            case UInkShapeType.Polyline:
            case UInkShapeType.Polygon:
                if (shape.Geometry is UInkLineGeometry lg)
                {
                    foreach (var p in lg.Points) pts.Add((p.X, p.Y));
                    if (shape.ShapeType == (int)UInkShapeType.Polygon && lg.Points.Count >= 3)
                        pts.Add((lg.Points[0].X, lg.Points[0].Y));
                }
                break;
            case UInkShapeType.Rectangle:
                if (shape.Geometry is UInkRectGeometry rr)
                {
                    double rx = rr.Width / 2.0, ry = rr.Height / 2.0;
                    double crx = rr.CornerRadiusX ?? 0, cry = rr.CornerRadiusY ?? 0;
                    if (crx > 0 && cry > 0 && crx <= rx && cry <= ry)
                        AddRoundedRect(pts, rx, ry, crx, cry);
                    else
                        AddSharpRect(pts, rx, ry);   // 本应用矩形无圆角：缺省/0/非法 → 直角
                    TransformRotate(pts, rr.CenterX, rr.CenterY, rr.Rotation ?? 0f);
                }
                break;
            case UInkShapeType.Square:
                if (shape.Geometry is UInkSquareGeometry sq)
                {
                    AddSharpRect(pts, sq.Size / 2.0, sq.Size / 2.0);
                    TransformRotate(pts, sq.CenterX, sq.CenterY, sq.Rotation ?? 0f);
                }
                break;
            case UInkShapeType.Ellipse:
                if (shape.Geometry is UInkRectGeometry er)
                {
                    AddEllipse(pts, er.Width / 2.0, er.Height / 2.0);
                    TransformRotate(pts, er.CenterX, er.CenterY, er.Rotation ?? 0f);
                }
                break;
            case UInkShapeType.Circle:
                if (shape.Geometry is UInkCircleGeometry cg)
                {
                    AddEllipse(pts, cg.Radius, cg.Radius);
                    TransformRotate(pts, cg.CenterX, cg.CenterY, 0f);
                }
                break;
        }
        return pts;
    }

    private static void AddSharpRect(List<(double x, double y)> pts, double rx, double ry)
    {
        pts.Add((-rx, -ry));
        pts.Add((rx, -ry));
        pts.Add((rx, ry));
        pts.Add((-rx, ry));
        pts.Add((-rx, -ry));
    }

    private static void AddRoundedRect(List<(double x, double y)> pts, double rx, double ry, double crx, double cry)
    {
        double r = Math.Max(crx, cry);
        double step = r > 0.25 ? 2 * Math.Acos(Math.Max(-1, 1 - 0.25 / r)) : Math.PI / 2;
        int sub = Math.Max(2, (int)Math.Ceiling((Math.PI / 2) / Math.Max(step, 1e-4)));
        for (int k = 0; k < 4; k++)
        {
            double ccx = (k == 0 || k == 1) ? rx - crx : -(rx - crx);
            double ccy = k < 2 ? -(ry - cry) : (ry - cry);
            double start = -Math.PI / 2 + k * Math.PI / 2;
            for (int j = 0; j <= sub; j++)
            {
                double a = start + j * (Math.PI / 2) / sub;
                pts.Add((ccx + crx * Math.Cos(a), ccy + cry * Math.Sin(a)));
            }
        }
        pts.Add(pts[0]);
    }

    private static void AddEllipse(List<(double x, double y)> pts, double rx, double ry)
    {
        double r = Math.Max(rx, ry);
        double step = r > 0.25 ? 2 * Math.Acos(Math.Max(-1, 1 - 0.25 / r)) : Math.PI / 2;
        int n = (int)Math.Clamp(Math.Ceiling(2 * Math.PI / Math.Max(step, 1e-4)), 16, 2048);
        for (int i = 0; i <= n; i++)
        {
            double a = 2 * Math.PI * i / n;
            pts.Add((rx * Math.Cos(a), ry * Math.Sin(a)));
        }
    }

    private static void TransformRotate(List<(double x, double y)> pts, double cx, double cy, double rot)
    {
        double cos = Math.Cos(rot), sin = Math.Sin(rot);
        for (int i = 0; i < pts.Count; i++)
        {
            var (x, y) = pts[i];
            pts[i] = (cx + x * cos - y * sin, cy + x * sin + y * cos);
        }
    }

    private static Stroke MakePolylineStroke(List<(double x, double y)> pts, DrawingAttributes da)
    {
        var sps = new StylusPointCollection(pts.Count);
        foreach (var p in pts) sps.Add(new StylusPoint(p.x, p.y, 0.5f));
        return new Stroke(sps, da);
    }

    private static void AddDashedStrokes(StrokeCollection output, List<(double x, double y)> pts,
        List<float> dash, float dashOffset, int lineCap, DrawingAttributes da)
    {
        if (pts.Count < 2) return;
        var cum = new double[pts.Count];
        for (int i = 1; i < pts.Count; i++)
        {
            double dx = pts[i].x - pts[i - 1].x, dy = pts[i].y - pts[i - 1].y;
            cum[i] = cum[i - 1] + Math.Sqrt(dx * dx + dy * dy);
        }
        double totalLen = cum[pts.Count - 1];
        if (!(totalLen > 0)) return;
        double pat = 0;
        foreach (var d in dash) pat += d;
        if (!(pat > 0) || !double.IsFinite(pat)) return;
        double cursor = ((dashOffset % pat) + pat) % pat;

        int idx = -1;
        double into = 0, acc = 0;
        for (int k = 0; k < dash.Count; k++)
        {
            double len = dash[k];
            if (len == 0)
            {
                if (cursor == acc) { idx = k; into = 0; break; }
                continue;
            }
            if (cursor < acc + len) { idx = k; into = cursor - acc; break; }
            acc += len;
        }
        if (idx < 0) { idx = 0; into = 0; }
        double remaining = dash[idx] - into;

        double s = 0;
        int guard = 0;
        while (s < totalLen - 1e-9 && guard++ < 200000)
        {
            if (remaining <= 0)
            {
                // 零长度实线段：Round=圆点 / Square=方点（本应用以单点圆点近似）/ Butt 不可见
                if (dash[idx] == 0 && (idx & 1) == 0 && lineCap != 2)
                {
                    var dot = PointAt(pts, cum, s);
                    if (dot.HasValue) output.Add(MakePolylineStroke(new List<(double x, double y)> { (dot.Value.x, dot.Value.y) }, da));
                }
                idx = (idx + 1) % dash.Count;
                remaining = dash[idx];
                continue;
            }
            double seg = Math.Min(remaining, totalLen - s);
            if ((idx & 1) == 0 && seg > 1e-9)
            {
                var sub = ExtractSubPath(pts, cum, s, s + seg);
                if (sub.Count >= 2) output.Add(MakePolylineStroke(sub, da));
            }
            s += seg;
            remaining -= seg;
        }
    }

    private static (double x, double y)? PointAt(List<(double x, double y)> pts, double[] cum, double s)
    {
        if (pts.Count == 0) return null;
        if (s <= 0) return pts[0];
        if (s >= cum[pts.Count - 1]) return pts[pts.Count - 1];
        for (int i = 1; i < pts.Count; i++)
        {
            if (s <= cum[i])
            {
                double seg = cum[i] - cum[i - 1];
                if (seg <= 1e-12) return pts[i];
                double t = (s - cum[i - 1]) / seg;
                return (pts[i - 1].x + (pts[i].x - pts[i - 1].x) * t,
                        pts[i - 1].y + (pts[i].y - pts[i - 1].y) * t);
            }
        }
        return pts[pts.Count - 1];
    }

    private static List<(double x, double y)> ExtractSubPath(List<(double x, double y)> pts, double[] cum, double s0, double s1)
    {
        var list = new List<(double x, double y)>();
        if (!(s1 > s0 + 1e-9)) return list;
        var start = PointAt(pts, cum, s0);
        var end = PointAt(pts, cum, s1);
        if (!start.HasValue || !end.HasValue) return list;
        list.Add((start.Value.x, start.Value.y));
        for (int i = 1; i < pts.Count - 1; i++)
        {
            if (cum[i] > s0 + 1e-9 && cum[i] < s1 - 1e-9)
                list.Add(pts[i]);
        }
        list.Add((end.Value.x, end.Value.y));
        return list;
    }

    private static void AddArrowHead(StrokeCollection output, List<(double x, double y)> pts, bool atStart, DrawingAttributes da, double width)
    {
        if (pts.Count < 2) return;
        (double x, double y) tip = atStart ? pts[0] : pts[^1];
        (double x, double y) other = atStart ? pts[1] : pts[^2];
        double dx = tip.x - other.x, dy = tip.y - other.y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (!(len > 1e-9)) return;
        dx /= len;
        dy /= len;
        double nx = -dy, ny = dx;
        double L = Math.Max(width * 3.0, 6.0);
        double W = Math.Max(width * 1.5, 3.0);
        output.Add(MakePolylineStroke(new List<(double x, double y)>
        {
            (tip.x - dx * L + nx * W, tip.y - dy * L + ny * W),
            (tip.x, tip.y),
            (tip.x - dx * L - nx * W, tip.y - dy * L - ny * W)
        }, da));
    }

    // ══════════════════════════════════════════════════════════
    // Board 图片 ↔ Media 辅助
    // ══════════════════════════════════════════════════════════

    public static UInkMedia BoardImageToMedia(UInkBoardImageData image, string path)
    {
        double[] mt = image.Matrix is { Length: 6 } ? image.Matrix : new double[] { 1, 0, 0, 1, 0, 0 };
        return new UInkMedia
        {
            Path = path,
            MimeType = "image/png",
            Width = (float)image.Width,
            Height = (float)image.Height,
            Transform = new[]
            {
                (float)mt[0], (float)mt[1], (float)mt[2], (float)mt[3],
                (float)(mt[4] + image.X), (float)(mt[5] + image.Y)
            },
            Opacity = (float)Math.Clamp(image.Opacity, 0, 1),
            Fit = 0
        };
    }

    public static bool TryMediaToBoardImage(UInkMedia media, byte[]? archiveBytes, out UInkBoardImageData? data, Action<string>? note = null)
    {
        data = null;
        if (archiveBytes == null || archiveBytes.Length == 0)
        {
            note?.Invoke("EXTRA-11");
            return false;
        }
        string mime = (media.MimeType ?? "").ToLowerInvariant();
        if (mime == "image/svg+xml")
        {
            note?.Invoke("MEDIA-7");   // SVG 不支持（静态安全降级不渲染）
            return false;
        }
        if (!mime.StartsWith("image/"))
        {
            note?.Invoke("EXTRA-10");
            return false;
        }
        var bmp = DecodeBitmap(archiveBytes, note);
        if (bmp == null) return false;
        if (media.Crop != null)
        {
            int x = (int)Math.Round(Math.Max(0, media.Crop.X));
            int y = (int)Math.Round(Math.Max(0, media.Crop.Y));
            int w = (int)Math.Round(Math.Min(bmp.PixelWidth - x, media.Crop.Width));
            int h = (int)Math.Round(Math.Min(bmp.PixelHeight - y, media.Crop.Height));
            if (w > 0 && h > 0 && x >= 0 && y >= 0 && x + w <= bmp.PixelWidth && y + h <= bmp.PixelHeight)
            {
                var cropped = new CroppedBitmap(bmp, new Int32Rect(x, y, w, h));
                cropped.Freeze();
                bmp = cropped;
            }
            else note?.Invoke("MEDIA-3");
        }
        var png = EncodePng(bmp);
        if (png == null) return false;
        float[] m = media.Transform ?? UInkMedia.IdentityMatrix();
        if (m.Length != 6 || !Array.TrueForAll(m, float.IsFinite)) m = UInkMedia.IdentityMatrix();
        double width = media.Width ?? bmp.PixelWidth;
        double height = media.Height ?? bmp.PixelHeight;
        if (!(width > 0) || !(height > 0)) return false;
        data = new UInkBoardImageData
        {
            X = m[4],
            Y = m[5],
            Width = width,
            Height = height,
            Opacity = Math.Clamp(media.Opacity ?? 1f, 0f, 1f),
            Matrix = new double[] { m[0], m[1], m[2], m[3], 0, 0 },
            Png = png
        };
        if (media.Fit is int fit && fit != 0) note?.Invoke("mediaFitApprox");
        return true;
    }

    private static BitmapSource? DecodeBitmap(byte[] bytes, Action<string>? note)
    {
        try
        {
            using var probeStream = new MemoryStream(bytes, writable: false);
            var probe = BitmapFrame.Create(probeStream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if ((long)probe.PixelWidth * probe.PixelHeight > 64L * 1024 * 1024)
            {
                note?.Invoke("EXTRA-8");
                return null;
            }
            using var ms = new MemoryStream(bytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or InvalidOperationException or ArgumentException)
        {
            note?.Invoke("EXTRA-10");
            return null;
        }
    }

    private static byte[]? EncodePng(BitmapSource bmp)
    {
        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    private static Color BlockColor(UInkColor? color, float opacity)
    {
        uint rgb = color?.Fallback ?? 0;
        return Color.FromArgb((byte)Math.Round(Math.Clamp(opacity, 0, 1) * 255f),
            (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    }

    private static Color BlockColorRgb(uint rgb, float opacity) =>
        Color.FromArgb((byte)Math.Round(Math.Clamp(opacity, 0, 1) * 255f),
            (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static uint RgbOf(Color c) => (uint)((c.R << 16) | (c.G << 8) | c.B);
}
