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
        else if (ink.Nib == null &&
                 (ink.InkType == (int)UInkInkType.Highlighter || ink.InkType == (int)UInkInkType.AdvancedHighlighter))
        {
            // UInk 1.0 文件没有 nib 字段（1.1 新增）：荧光笔按 Inkeys 惯例 1:8 竖直矩形还原（VER-5 尽力读取，
            // width 即笔尖高度，见笔尖与端帽页「Inkeys 的取值」）
            rectangle = true;
            aspect = 0.125;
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
    // Inkeys 附加级 Erase Ink：导入时把擦除烘焙进笔画几何（规范兼容导出条款：
    // 被擦到的 Ink/Shape 切断成剩余片段、删除 Erase Ink），使导入画面与 Inkeys 一致
    // ══════════════════════════════════════════════════════════

    private readonly struct EraseSample
    {
        public readonly double X, Y, HalfW, HalfH;
        public readonly bool Rect;
        public EraseSample(double x, double y, double halfW, double halfH, bool rect)
            => (X, Y, HalfW, HalfH, Rect) = (x, y, halfW, halfH, rect);
    }

    /// <summary>把一条 Erase Ink 作用于已收集的笔画（INK-11）：按 nib 形状（圆形/矩形）× 每点宽度 × viewport
    /// 缩放，沿轨迹密集采样并把命中的笔画切断为剩余片段（片段保留原 DrawingAttributes）。</summary>
    public static void ApplyEraseInk(StrokeCollection strokes, UInkInk erase, UInkViewportTransform vp,
        Action<string>? note = null)
    {
        if (erase.Points == null || erase.Points.Length == 0 || strokes.Count == 0) return;
        if (erase.Nib != null && erase.Nib.Orientation == 1) note?.Invoke("nibDirectionApprox");

        bool rect = erase.Nib != null && erase.Nib.Shape == 1 &&
                    erase.Nib.Aspect.HasValue && float.IsFinite(erase.Nib.Aspect.Value) && erase.Nib.Aspect.Value > 0;
        if (erase.Nib != null && erase.Nib.Shape == 1 && !rect) note?.Invoke("NIB-6");
        double aspect = rect ? erase.Nib!.Aspect!.Value : 1.0;

        // 1) 轨迹稠密采样（INK-4：首点绝对、其余位移；width = 圆形直径 / 矩形笔尖高度）
        var samples = new List<EraseSample>();
        double x = 0, y = 0, prevX = 0, prevY = 0, maxHalf = 1;
        for (int i = 0; i < erase.Points.Length && samples.Count < 200_000; i++)
        {
            var p = erase.Points[i];
            x = i == 0 ? p.X : x + p.X;
            y = i == 0 ? p.Y : y + p.Y;
            double w = p.Width * vp.Len;
            if (!double.IsFinite(w) || w <= 0) w = vp.Len;
            double halfH = w / 2.0;
            double halfW = rect ? halfH * aspect : halfH;
            if (i > 0)
            {
                double dx = x - prevX, dy = y - prevY;
                double len = Math.Sqrt(dx * dx + dy * dy);
                double step = Math.Max(0.5, Math.Min(halfW, halfH) * 0.6);
                int n = Math.Clamp((int)(len / step), 1, 4096);
                for (int k = 1; k < n && samples.Count < 200_000; k++)
                {
                    double t = (double)k / n;
                    samples.Add(new EraseSample(vp.MapX(prevX + dx * t), vp.MapY(prevY + dy * t), halfW, halfH, rect));
                }
            }
            samples.Add(new EraseSample(vp.MapX(x), vp.MapY(y), halfW, halfH, rect));
            prevX = x;
            prevY = y;
            maxHalf = Math.Max(maxHalf, Math.Max(halfW, halfH));
        }
        if (samples.Count == 0) return;

        // 2) 均匀网格加速命中
        double cell = Math.Max(4.0, maxHalf * 2.0);
        var grid = new Dictionary<(int, int), List<int>>();
        for (int si = 0; si < samples.Count; si++)
        {
            var key = ((int)Math.Floor(samples[si].X / cell), (int)Math.Floor(samples[si].Y / cell));
            if (!grid.TryGetValue(key, out var list)) grid[key] = list = new List<int>();
            list.Add(si);
        }

        // 3) 逐笔画命中切断（未命中连续段替换原笔画；Erase 不作用于 Media）
        var toRemove = new List<Stroke>();
        var toAdd = new List<Stroke>();
        foreach (Stroke stroke in strokes)
        {
            bool anyHit = false;
            var runs = new List<StylusPointCollection>();
            StylusPointCollection? cur = null;
            foreach (StylusPoint sp in stroke.StylusPoints)
            {
                if (HitErase(samples, grid, cell, sp.X, sp.Y))
                {
                    anyHit = true;
                    cur = null;
                }
                else
                {
                    if (cur == null) { cur = new StylusPointCollection(); runs.Add(cur); }
                    cur.Add(sp);
                }
            }
            if (!anyHit) continue;
            toRemove.Add(stroke);
            var da = stroke.DrawingAttributes;
            foreach (var run in runs)
                if (run.Count > 0) toAdd.Add(new Stroke(run, da.Clone()));
        }
        if (toRemove.Count == 0) return;
        foreach (Stroke s in toRemove) strokes.Remove(s);
        foreach (Stroke s in toAdd) strokes.Add(s);
    }

    private static bool HitErase(List<EraseSample> samples, Dictionary<(int, int), List<int>> grid,
        double cell, double px, double py)
    {
        int cx = (int)Math.Floor(px / cell), cy = (int)Math.Floor(py / cell);
        for (int gx = cx - 1; gx <= cx + 1; gx++)
            for (int gy = cy - 1; gy <= cy + 1; gy++)
            {
                if (!grid.TryGetValue((gx, gy), out var list)) continue;
                foreach (int si in list)
                {
                    var s = samples[si];
                    double dx = Math.Abs(px - s.X), dy = Math.Abs(py - s.Y);
                    if (dx > s.HalfW || dy > s.HalfH) continue;
                    if (s.Rect) return true;
                    double nx = dx / s.HalfW, ny = dy / s.HalfH;
                    if (nx * nx + ny * ny <= 1.0) return true;
                }
            }
        return false;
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
        }
        else
        {
            rgb = fill!.Color?.Fallback ?? 0;
            opacity = fill.Opacity;
            width = vp.Length(4);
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

        // 核心级：单色填充（SHAPE-4 闭合图形；填充在下、描边在上）
        bool filled = false;
        if (fill != null && closed)
        {
            var fillDa = new DrawingAttributes
            {
                Color = BlockColorRgb(fill.Color?.Fallback ?? 0, fill.Opacity),
                IgnorePressure = true,
                FitToCurve = false,
                StylusTip = StylusTip.Ellipse,
                StylusTipTransform = Matrix.Identity
            };
            Stroke? roundFill = TryMakeRoundFillStroke(shape, fill, fillDa, vp);
            if (roundFill != null)
            {
                result.Add(roundFill);
                filled = true;
            }
            else
            {
                foreach (Stroke fs in MakeFillStrokes(pts, fillDa, vp)) result.Add(fs);
                filled = result.Count > 0;
            }
        }
        if (st == null)
        {
            if (!filled)
            {
                note?.Invoke("shapeFillApprox");
                result.Add(MakePolylineStroke(pts, da));
            }
            return result.Count > 0 ? result : null;
        }
        if (fill != null && !filled) note?.Invoke("shapeFillApprox");

        bool hasDash = st?.DashArray is { Count: > 0 } &&
                       st.DashArray.Count % 2 == 0 &&
                       st.DashArray.TrueForAll(v => float.IsFinite(v) && v >= 0) &&
                       st.DashArray.Exists(v => v > 0);
        if (st?.DashArray is { Count: > 0 } && !hasDash) note?.Invoke("SHAPE-7");
        if (hasDash)
        {
            float dashOffset = st!.DashOffset ?? 0f;
            if (!float.IsFinite(dashOffset)) dashOffset = 0f;
            // CANVAS-17/SHAPE-6：dashArray 与 dashOffset 和坐标同单位，随 viewport 缩放
            var dashScaled = new List<float>(st.DashArray!.Count);
            foreach (var d in st.DashArray!) dashScaled.Add((float)(d * vp.Len));
            AddDashedStrokes(result, pts, dashScaled, (float)(dashOffset * vp.Len), st.LineCap ?? 0, da);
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
            // 角序：0 右上 → 1 右下 → 2 左下 → 3 左上（顺时针，y 轴向下）
            double ccx = (k == 0 || k == 1) ? rx - crx : -(rx - crx);
            double ccy = (k == 0 || k == 3) ? -(ry - cry) : (ry - cry);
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

    /// <summary>几何墨迹点（填充 Circle）一律用正圆绘制：单点墨迹 + 圆笔尖（Width = Height），直径按等比长度系数换算；
    /// 其它几何填充返回 null，由扫描线填充处理。</summary>
    private static Stroke? TryMakeRoundFillStroke(UInkShape shape, UInkFill fill, DrawingAttributes fillDa,
        UInkViewportTransform vp)
    {
        if (shape.ShapeType != (int)UInkShapeType.Circle || shape.Geometry is not UInkCircleGeometry cg) return null;
        double cx = vp.MapX(cg.CenterX), cy = vp.MapY(cg.CenterY);
        if (!(cx >= StylusPoint.MinXY && cx <= StylusPoint.MaxXY && cy >= StylusPoint.MinXY && cy <= StylusPoint.MaxXY))
            return null;
        double diameter = 2.0 * cg.Radius * vp.Len;
        if (!double.IsFinite(diameter) ||
            diameter < DrawingAttributes.MinWidth || diameter > DrawingAttributes.MaxWidth ||
            diameter < DrawingAttributes.MinHeight || diameter > DrawingAttributes.MaxHeight)
            return null;
        var da = new DrawingAttributes
        {
            Color = fillDa.Color,
            Width = diameter,
            Height = diameter,
            IgnorePressure = true,
            FitToCurve = false,
            StylusTip = StylusTip.Ellipse,
            StylusTipTransform = Matrix.Identity
        };
        return new Stroke(new StylusPointCollection { new StylusPoint(cx, cy) }, da);
    }

    /// <summary>闭合轮廓的单色填充：扫描线求交成对切段，用与间距等宽的横向笔画铺满（SHAPE-4 非零环绕，
    /// 轮廓为简单环时与偶奇规则等价）。返回填充笔画列表（可能为空 = 退化几何）。</summary>
    private static List<Stroke> MakeFillStrokes(List<(double x, double y)> ring, DrawingAttributes fillDa,
        UInkViewportTransform vp)
    {
        var list = new List<Stroke>();
        if (ring.Count < 3) return list;
        double minY = double.MaxValue, maxY = double.MinValue;
        foreach (var p in ring)
        {
            if (!double.IsFinite(p.y)) return list;
            if (p.y < minY) minY = p.y;
            if (p.y > maxY) maxY = p.y;
        }
        double spacing = Math.Clamp(vp.Length(4), 2.0, 12.0);
        if (!(spacing > 0)) return list;
        fillDa.Width = spacing;
        fillDa.Height = spacing;
        var xs = new List<double>(16);
        int guard = 0;
        for (double y = minY + spacing / 2; y < maxY && guard++ < 4096; y += spacing)
        {
            xs.Clear();
            for (int i = 0, n = ring.Count; i < n - 1; i++)
            {
                var a = ring[i];
                var b = ring[i + 1];
                if ((a.y <= y && b.y > y) || (b.y <= y && a.y > y))
                    xs.Add(a.x + (b.x - a.x) * (y - a.y) / (b.y - a.y));
            }
            if (xs.Count < 2) continue;
            xs.Sort();
            for (int k = 0; k + 1 < xs.Count; k += 2)
            {
                double x0 = xs[k], x1 = xs[k + 1];
                if (x1 - x0 < 0.5) continue;
                double mx = (x0 + x1) / 2;
                list.Add(MakePolylineStroke(new List<(double x, double y)> { (x0, y), (mx, y), (x1, y) }, fillDa));
            }
        }
        return list;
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
    // 图形导出：带 UInkShapeTag 标记的 Stroke → UInk Shape 块
    // ══════════════════════════════════════════════════════════

    /// <summary>导出入口：按图形标记（UInkShapeTag）把一组笔画转成 UInk 块（Shape 或回退 Ink）。
    /// 同 group 的笔画（虚线拆段/多部件）按 PartIndex 排序后合并输出并共享 undoId。</summary>
    public static void AppendExportBlocks(IEnumerable<Stroke> strokes, IList<UInkBlock> output,
        ref uint undoId, Action<string>? note = null)
    {
        var list = new List<Stroke>();
        foreach (Stroke s in strokes) list.Add(s);
        int n = list.Count;
        var tags = new UInkShapeTagInfo?[n];
        var groups = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int i = 0; i < n; i++)
        {
            if (!UInkShapeTag.TryParse(list[i], out var tag)) continue;
            tags[i] = tag;
            if (tag.Group == null) continue;
            if (!groups.TryGetValue(tag.Group, out var members))
                groups[tag.Group] = members = new List<int>();
            members.Add(i);
        }

        var consumed = new bool[n];
        for (int i = 0; i < n; i++)
        {
            if (consumed[i]) continue;
            consumed[i] = true;
            var tag = tags[i];
            if (tag == null)
            {
                AddInkBlock(list[i], output, ref undoId, note);
                continue;
            }
            string? group = tag.Value.Group;
            if (group == null || !groups.TryGetValue(group, out var members))
            {
                AddShapeOrInk(list[i], tag.Value.Mode, output, ref undoId, note);
                continue;
            }
            foreach (int mi in members) consumed[mi] = true;
            if (members.Count == 1)
            {
                AddShapeOrInk(list[i], tag.Value.Mode, output, ref undoId, note);
                continue;
            }
            members.Sort((a, b) => tags[a]!.Value.PartIndex.CompareTo(tags[b]!.Value.PartIndex));
            var memberStrokes = new List<Stroke>(members.Count);
            foreach (int mi in members) memberStrokes.Add(list[mi]);
            AppendGroupBlocks(memberStrokes, tag.Value.Mode, output, ref undoId, note);
        }
    }

    private static void AddInkBlock(Stroke stroke, IList<UInkBlock> output, ref uint undoId, Action<string>? note)
    {
        var ink = StrokeToInk(stroke, note);
        if (ink == null) return;
        ink.UndoId = undoId++;
        output.Add(ink);
    }

    private static void AddShapeOrInk(Stroke stroke, int mode, IList<UInkBlock> output,
        ref uint undoId, Action<string>? note)
    {
        UInkShape? shape = mode > 0 ? TryShapeBlock(stroke, mode, note) : null;
        if (shape != null)
        {
            shape.UndoId = undoId++;
            output.Add(shape);
            return;
        }
        AddInkBlock(stroke, output, ref undoId, note);
    }

    private static void AppendGroupBlocks(List<Stroke> group, int mode, IList<UInkBlock> output,
        ref uint undoId, Action<string>? note)
    {
        uint undo = undoId;
        int before = output.Count;
        bool merged = false;
        if (mode == 8 || mode == 18)
            merged = TryAppendMergedDashedLine(group, mode, output, undo);
        else if (mode == 10)
            merged = TryAppendMergedDashedCircle(group, output, undo);
        else if ((mode == 24 || mode == 25) && IsAllShortSegments(group))
            merged = TryAppendMergedDashedLines(group, output, undo);

        if (!merged)
        {
            foreach (Stroke stroke in group)
            {
                UInkShape? shape = TryShapeBlock(stroke, mode, note);
                if (shape != null)
                {
                    shape.UndoId = undo;
                    output.Add(shape);
                    continue;
                }
                var ink = StrokeToInk(stroke, note);
                if (ink == null) continue;
                ink.UndoId = undo;
                output.Add(ink);
            }
        }
        // SHAPE-11：组内全部为 Shape 时写图形对象层（首部件完整 object，后续 ref+partIndex，共享 undoId）
        int partTotal = output.Count - before;
        if (partTotal > 1)
        {
            bool allShapes = true;
            for (int i = before; i < output.Count; i++)
                if (output[i] is not UInkShape) { allShapes = false; break; }
            if (allShapes)
            {
                string id = Guid.NewGuid().ToString("D");
                for (int i = before, pi = 0; i < output.Count; i++, pi++)
                {
                    var sh = (UInkShape)output[i];
                    sh.Object = pi == 0
                        ? new UInkShapeObject { Id = id, Revision = 1, PartCount = (uint)partTotal }
                        : new UInkShapeObject { Ref = id, PartIndex = (uint)pi };
                }
            }
        }
        if (output.Count > before) undoId++;
    }

    private static bool IsAllShortSegments(List<Stroke> group)
    {
        if (group.Count == 0) return false;
        foreach (Stroke s in group)
        {
            StylusPointCollection sp = s.StylusPoints;
            if (sp.Count != 2) return false;
            double dx = sp[1].X - sp[0].X, dy = sp[1].Y - sp[0].Y;
            if (Math.Sqrt(dx * dx + dy * dy) > 5.01) return false;
        }
        return true;
    }

    private static bool TryAppendMergedDashedLine(List<Stroke> group, int mode, IList<UInkBlock> output, uint undo)
    {
        StylusPointCollection first = group[0].StylusPoints;
        StylusPointCollection last = group[group.Count - 1].StylusPoints;
        if (first.Count == 0 || last.Count == 0) return false;
        var p0 = new UInkShapePoint((float)first[0].X, (float)first[0].Y);
        var p1 = new UInkShapePoint((float)last[last.Count - 1].X, (float)last[last.Count - 1].Y);
        if (p0.X == p1.X && p0.Y == p1.Y) return false;

        UInkStroke style = ShapeStrokeStyle(group[0]);
        // 与 ShapeGenerateDashedLineStrokeCollection / ShapeGenerateDotLineStrokeCollection 的生成参数一致
        style.DashArray = mode == 18 ? new List<float> { 0f, 8.28f } : new List<float> { 5f, 8.8f };
        style.DashOffset = 0f;
        style.LineCap = 0;   // Round（SHAPE-7 点线必须 Round 或 Square）
        UInkShape shape = NewLineShape(p0, p1, style);
        shape.UndoId = undo;
        output.Add(shape);
        return true;
    }

    private static bool TryAppendMergedDashedCircle(List<Stroke> group, IList<UInkBlock> output, uint undo)
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        int total = 0;
        foreach (Stroke s in group)
        {
            foreach (StylusPoint p in s.StylusPoints)
            {
                double x = p.X, y = p.Y;
                if (!double.IsFinite(x) || !double.IsFinite(y)) return false;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
                total++;
            }
        }
        if (total < 4) return false;
        double w = maxX - minX, h = maxY - minY;
        if (!(w > 0) || !(h > 0)) return false;
        float radius = (float)((w + h) / 4.0);
        if (!(radius > 0)) return false;

        UInkStroke style = ShapeStrokeStyle(group[0]);
        // 与 ShapeGenerateDashedLineEllipseStrokeCollection 生成参数一致：弧长 0.05πr，周期 1.66 × 0.05πr
        style.DashArray = new List<float>
        {
            (float)(0.05 * Math.PI * radius),
            (float)(0.66 * 0.05 * Math.PI * radius)
        };
        style.DashOffset = 0f;
        style.LineCap = 0;
        var shape = new UInkShape
        {
            ShapeType = (int)UInkShapeType.Circle,
            Geometry = new UInkCircleGeometry
            {
                CenterX = (float)((minX + maxX) / 2.0),
                CenterY = (float)((minY + maxY) / 2.0),
                Radius = radius
            },
            Stroke = style,
            UndoId = undo
        };
        output.Add(shape);
        return true;
    }

    private static bool TryAppendMergedDashedLines(List<Stroke> group, IList<UInkBlock> output, uint undo)
    {
        var clusters = new List<List<Stroke>>();
        foreach (Stroke s in group)
        {
            if (s.StylusPoints.Count < 2) return false;
            if (clusters.Count == 0 || !SameDashedLine(clusters[^1], s))
                clusters.Add(new List<Stroke>());
            clusters[^1].Add(s);
        }
        bool added = false;
        foreach (var cluster in clusters)
        {
            StylusPointCollection a = cluster[0].StylusPoints;
            StylusPointCollection b = cluster[^1].StylusPoints;
            var p0 = new UInkShapePoint((float)a[0].X, (float)a[0].Y);
            var p1 = new UInkShapePoint((float)b[b.Count - 1].X, (float)b[b.Count - 1].Y);
            if (p0.X == p1.X && p0.Y == p1.Y) continue;
            UInkStroke style = ShapeStrokeStyle(cluster[0]);
            style.DashArray = new List<float> { 5f, 8.8f };
            style.DashOffset = 0f;
            style.LineCap = 0;
            UInkShape shape = NewLineShape(p0, p1, style);
            shape.UndoId = undo;
            output.Add(shape);
            added = true;
        }
        return added;
    }

    private static bool SameDashedLine(List<Stroke> cluster, Stroke next)
    {
        StylusPointCollection a = cluster[0].StylusPoints;
        StylusPointCollection b = next.StylusPoints;
        if (a.Count < 2 || b.Count < 2) return false;
        double adx = a[1].X - a[0].X, ady = a[1].Y - a[0].Y;
        double alen = Math.Sqrt(adx * adx + ady * ady);
        double bdx = b[1].X - b[0].X, bdy = b[1].Y - b[0].Y;
        double blen = Math.Sqrt(bdx * bdx + bdy * bdy);
        if (!(alen > 0) || !(blen > 0)) return false;
        double cos = (adx * bdx + ady * bdy) / (alen * blen);
        if (Math.Abs(cos) < 0.99875) return false;   // 方向差 > 约 2.9°：另一条渐近线
        double dist = Math.Abs((b[0].X - a[0].X) * ady - (b[0].Y - a[0].Y) * adx) / alen;
        return dist <= 1.0;
    }

    private static UInkStroke ShapeStrokeStyle(Stroke stroke)
    {
        DrawingAttributes da = stroke.DrawingAttributes;
        double w = da.Width, h = da.Height;
        Matrix tip = da.StylusTipTransform;
        double det = Math.Abs(tip.M11 * tip.M22 - tip.M12 * tip.M21);
        double diameter = Math.Sqrt(Math.Abs(w * h * (det > 0 ? det : 1)));
        if (!double.IsFinite(diameter) || diameter <= 0) diameter = Math.Max(1, da.Width);
        return new UInkStroke
        {
            Color = new UInkColor { Fallback = RgbOf(da.Color) },
            Opacity = Math.Clamp(da.Color.A / 255f, 0f, 1f),
            Width = (float)diameter
        };
    }

    private static List<UInkShapePoint>? ShapePointsOf(Stroke stroke)
    {
        StylusPointCollection sp = stroke.StylusPoints;
        if (sp == null) return null;
        var list = new List<UInkShapePoint>(sp.Count);
        foreach (StylusPoint p in sp)
        {
            float x = (float)p.X, y = (float)p.Y;
            if (!float.IsFinite(x) || !float.IsFinite(y)) return null;
            list.Add(new UInkShapePoint(x, y));
        }
        return list;
    }

    /// <summary>把带图形标记的 Stroke 转成 UInk Shape（几何由点集/包围盒/协方差拟合）；无法可靠转换返回 null（调用方回退 Ink）。</summary>
    private static UInkShape? TryShapeBlock(Stroke stroke, int mode, Action<string>? note)
    {
        List<UInkShapePoint>? pts = ShapePointsOf(stroke);
        if (pts == null || pts.Count == 0) return null;
        UInkStroke style = ShapeStrokeStyle(stroke);
        switch (mode)
        {
            case 1:
                return pts.Count >= 2 ? NewLineShape(pts[0], pts[^1], style) : null;
            case 2:
                if (pts.Count < 2) return null;
                style.EndMarker = 1;   // OpenArrow（SHAPE-9：箭头用 marker 表达，不再画箭头两翼）
                return NewLineShape(pts[0], pts[1], style);
            case 3:
            case 19:
                return MakeRectShape(pts, style);
            case 4:
            case 16:
            case 23:
                return MakeEllipseShape(pts, style);
            case 5:
                return MakeCircleShape(pts, style);
            case 6:
            case 7:
            case 9:
            case 11:
            case 12:
            case 13:
            case 14:
            case 15:
            case 17:
            case 20:
            case 21:
            case 22:
            case 24:
            case 25:
                return MakeShapeFromGeneric(pts, style, mode);
            case UInkShapeTag.RecognizeCircle:
                return MakeCircleShape(pts, style);
            case UInkShapeTag.RecognizeEllipse:
                return MakeEllipseShape(pts, style);
            case UInkShapeTag.RecognizeRectangle:
            case UInkShapeTag.RecognizeSquare:
                return MakeRotatedRectShape(pts, style);
            case UInkShapeTag.RecognizeTriangle:
            case UInkShapeTag.RecognizeDiamond:
            case UInkShapeTag.RecognizeParallelogram:
            case UInkShapeTag.RecognizeQuadrilateral:
            case UInkShapeTag.RecognizeTrapezoid:
                return MakePolygonShape(pts, style);
            case UInkShapeTag.RecognizeLine:
                return pts.Count >= 2 ? NewLineShape(pts[0], pts[^1], style) : null;
            default:
                return null;
        }
    }

    private static UInkShape NewLineShape(UInkShapePoint p0, UInkShapePoint p1, UInkStroke style)
    {
        var geo = new UInkLineGeometry();
        geo.Points.Add(p0);
        geo.Points.Add(p1);
        return new UInkShape { ShapeType = (int)UInkShapeType.Line, Geometry = geo, Stroke = style };
    }

    private static void GetBounds(List<UInkShapePoint> pts, out float minX, out float minY, out float maxX, out float maxY)
    {
        minX = float.MaxValue; minY = float.MaxValue; maxX = float.MinValue; maxY = float.MinValue;
        foreach (UInkShapePoint p in pts)
        {
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }
    }

    private static double Dist(UInkShapePoint a, UInkShapePoint b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static List<UInkShapePoint> RemoveClosingDuplicate(List<UInkShapePoint> pts)
    {
        var list = new List<UInkShapePoint>(pts);
        if (list.Count > 1)
        {
            UInkShapePoint a = list[0], b = list[^1];
            if (Dist(a, b) <= 0.5) list.RemoveAt(list.Count - 1);
        }
        return list;
    }

    private static bool IsClosedLoop(List<UInkShapePoint> pts)
    {
        if (pts.Count < 4) return false;
        double d = Dist(pts[0], pts[^1]);
        GetBounds(pts, out float minX, out float minY, out float maxX, out float maxY);
        double diag = Math.Sqrt((maxX - minX) * (maxX - minX) + (maxY - minY) * (maxY - minY));
        return d <= Math.Max(0.5, diag * 0.02);
    }

    private static UInkShape? MakeRectShape(List<UInkShapePoint> pts, UInkStroke style)
    {
        GetBounds(pts, out float minX, out float minY, out float maxX, out float maxY);
        float w = maxX - minX, h = maxY - minY;
        if (!(w > 0) || !(h > 0)) return null;
        return new UInkShape
        {
            ShapeType = (int)UInkShapeType.Rectangle,
            Geometry = new UInkRectGeometry
            {
                CenterX = (minX + maxX) / 2f,
                CenterY = (minY + maxY) / 2f,
                Width = w,
                Height = h
            },
            Stroke = style
        };
    }

    private static UInkShape? MakeRotatedRectShape(List<UInkShapePoint> pts, UInkStroke style)
    {
        List<UInkShapePoint> corners = RemoveClosingDuplicate(pts);
        if (corners.Count < 4) return MakeRectShape(pts, style);
        UInkShapePoint p0 = corners[0], p1 = corners[1], p2 = corners[2], p3 = corners[3];
        double w = Dist(p0, p1), h = Dist(p1, p2);
        if (!(w > 0) || !(h > 0)) return MakeRectShape(pts, style);
        double cx = (p0.X + p1.X + p2.X + p3.X) / 4.0;
        double cy = (p0.Y + p1.Y + p2.Y + p3.Y) / 4.0;
        double rot = Math.Atan2(p1.Y - p0.Y, p1.X - p0.X);
        if (Math.Abs(rot) < 1e-4) rot = 0;
        return new UInkShape
        {
            ShapeType = (int)UInkShapeType.Rectangle,
            Geometry = new UInkRectGeometry
            {
                CenterX = (float)cx,
                CenterY = (float)cy,
                Width = (float)w,
                Height = (float)h,
                Rotation = (float)rot
            },
            Stroke = style
        };
    }

    private static UInkShape? MakeEllipseShape(List<UInkShapePoint> pts, UInkStroke style)
    {
        if (pts.Count < 4) return null;
        double mx = 0, my = 0;
        foreach (UInkShapePoint p in pts) { mx += p.X; my += p.Y; }
        mx /= pts.Count;
        my /= pts.Count;
        double xx = 0, xy = 0, yy = 0;
        foreach (UInkShapePoint p in pts)
        {
            double dx = p.X - mx, dy = p.Y - my;
            xx += dx * dx;
            xy += dx * dy;
            yy += dy * dy;
        }
        xx /= pts.Count; xy /= pts.Count; yy /= pts.Count;
        // 采样点在参数角上均匀分布时，协方差特征值 = 半轴²/2（可还原旋转椭圆）
        double tr = xx + yy;
        double root = Math.Sqrt(Math.Max(0, (xx - yy) * (xx - yy) + 4 * xy * xy));
        double l1 = (tr + root) / 2, l2 = (tr - root) / 2;
        if (!(l1 > 0) || !(l2 > 0)) return null;
        double w = 2 * Math.Sqrt(2 * l1), h = 2 * Math.Sqrt(2 * l2);
        if (!double.IsFinite(w) || !double.IsFinite(h) || !(w > 0) || !(h > 0)) return null;
        double rotation = 0.5 * Math.Atan2(2 * xy, xx - yy);
        if (Math.Abs(rotation) < 1e-4) rotation = 0;
        return new UInkShape
        {
            ShapeType = (int)UInkShapeType.Ellipse,
            Geometry = new UInkRectGeometry
            {
                CenterX = (float)mx,
                CenterY = (float)my,
                Width = (float)w,
                Height = (float)h,
                Rotation = (float)rotation
            },
            Stroke = style
        };
    }

    private static UInkShape? MakeCircleShape(List<UInkShapePoint> pts, UInkStroke style)
    {
        if (pts.Count < 4) return null;
        GetBounds(pts, out float minX, out float minY, out float maxX, out float maxY);
        float cx = (minX + maxX) / 2f, cy = (minY + maxY) / 2f;
        double sum = 0;
        foreach (UInkShapePoint p in pts)
        {
            double dx = p.X - cx, dy = p.Y - cy;
            sum += Math.Sqrt(dx * dx + dy * dy);
        }
        double r = sum / pts.Count;
        if (!double.IsFinite(r) || !(r > 0)) return null;
        return new UInkShape
        {
            ShapeType = (int)UInkShapeType.Circle,
            Geometry = new UInkCircleGeometry { CenterX = cx, CenterY = cy, Radius = (float)r },
            Stroke = style
        };
    }

    private static UInkShape? MakePolylineShape(List<UInkShapePoint> pts, UInkStroke style)
    {
        if (pts.Count < 2) return null;
        var geo = new UInkLineGeometry();
        geo.Points.AddRange(pts);
        return new UInkShape { ShapeType = (int)UInkShapeType.Polyline, Geometry = geo, Stroke = style };
    }

    private static UInkShape? MakePolygonShape(List<UInkShapePoint> pts, UInkStroke style)
    {
        List<UInkShapePoint> ring = RemoveClosingDuplicate(pts);
        if (ring.Count < 3) return null;
        var geo = new UInkLineGeometry();
        geo.Points.AddRange(ring);
        return new UInkShape { ShapeType = (int)UInkShapeType.Polygon, Geometry = geo, Stroke = style };
    }

    /// <summary>多部件类图形（圆柱/圆锥/长方体/坐标系/抛物线/双曲线等）逐笔转换：
    /// 2 点→Line、闭合环→椭圆、其余折线→Polyline；单点（焦点）、虚线弧段/小段回退 Ink。</summary>
    private static UInkShape? MakeShapeFromGeneric(List<UInkShapePoint> pts, UInkStroke style, int mode)
    {
        if (pts.Count == 1) return null;
        if (pts.Count == 2)
        {
            // mode 9 的虚线小段（步长 5）：回退 Ink，避免把一条虚线拆成多个 Shape（SHAPE-8）
            if (mode == 9 && Dist(pts[0], pts[1]) <= 5.01) return null;
            return NewLineShape(pts[0], pts[1], style);
        }
        // mode 6/7 的虚线弧段（每段约 16 点）：回退 Ink
        if ((mode == 6 || mode == 7) && pts.Count < 48) return null;
        if (IsClosedLoop(pts) && pts.Count >= 8)
        {
            if (mode == 6 || mode == 7)
            {
                UInkShape? ellipse = MakeEllipseShape(pts, style);
                if (ellipse != null) return ellipse;
            }
            return MakePolygonShape(pts, style);
        }
        return MakePolylineShape(pts, style);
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

    public static bool TryMediaToBoardImage(UInkMedia media, byte[]? archiveBytes, UInkViewportTransform vp,
        out UInkBoardImageData? data, Action<string>? note = null)
    {
        data = null;
        if (archiveBytes == null || archiveBytes.Length == 0)
        {
            note?.Invoke("EXTRA-11");
            return false;
        }
        string mime = (media.MimeType ?? "").ToLowerInvariant();
        // EXTRA-10：标准级注册图片类型白名单 + 魔数与 mimeType 一致性嗅探
        if (!MatchesMimeMagic(mime, archiveBytes))
        {
            note?.Invoke("EXTRA-10");
            return false;
        }
        BitmapSource? bmp;
        if (mime == "image/svg+xml")
        {
            // MEDIA-7 / EXTRA-9：安全静态渲染（禁脚本/外链），按 Media 框尺寸出图
            bmp = SvgRenderer.Render(archiveBytes, media.Width ?? 0, media.Height ?? 0);
            if (bmp == null)
            {
                note?.Invoke("EXTRA-10");
                return false;
            }
        }
        else
        {
            bmp = DecodeBitmap(archiveBytes, note);
            if (bmp == null) return false;
        }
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
        float[] m = media.Transform ?? UInkMedia.IdentityMatrix();
        if (m.Length != 6 || !Array.TrueForAll(m, float.IsFinite)) m = UInkMedia.IdentityMatrix();
        double width = media.Width ?? bmp.PixelWidth;
        double height = media.Height ?? bmp.PixelHeight;
        if (!(width > 0) || !(height > 0)) return false;

        // MEDIA-1：先 crop、再按 fit 放进框、最后 transform（fit 折算进框尺寸/偏移，Cover/None 裁切烘焙进位图）
        double boxW = width, boxH = height, offX = 0, offY = 0;
        int fit = media.Fit ?? 0;
        double iw = bmp.PixelWidth, ih = bmp.PixelHeight;
        if (fit == 1)         // Contain：等比完整放进框内居中，空白透明
        {
            double s = Math.Min(width / iw, height / ih);
            if (s > 0 && double.IsFinite(s))
            {
                boxW = iw * s;
                boxH = ih * s;
                offX = (width - boxW) / 2.0;
                offY = (height - boxH) / 2.0;
            }
        }
        else if (fit == 2)    // Cover：等比铺满框居中，超出裁掉（裁到框宽高比后按 Fill 拉伸）
        {
            var cropRect = AspectCropRect(iw, ih, width, height);
            if (cropRect.HasValue)
            {
                var c = new CroppedBitmap(bmp, cropRect.Value);
                c.Freeze();
                bmp = c;
            }
        }
        else if (fit == 3)    // None：原始像素 1:1 放框左上角，超出裁掉
        {
            int cw = (int)Math.Min(iw, Math.Max(1, Math.Floor(width)));
            int ch = (int)Math.Min(ih, Math.Max(1, Math.Floor(height)));
            if (cw < iw || ch < ih)
            {
                var c = new CroppedBitmap(bmp, new Int32Rect(0, 0, cw, ch));
                c.Freeze();
                bmp = c;
            }
            boxW = cw;
            boxH = ch;
        }
        // CANVAS-17：Media 同样受 viewport 映射（框尺寸与位置逐轴缩放）
        // fit 偏移先经媒体 transform 的线性部分（MEDIA-1：crop → fit → transform 顺序）
        var png = EncodePng(bmp);
        if (png == null) return false;
        double tx = m[0] * offX + m[2] * offY + m[4];
        double ty = m[1] * offX + m[3] * offY + m[5];
        data = new UInkBoardImageData
        {
            X = vp.MapX(tx),
            Y = vp.MapY(ty),
            Width = Math.Max(1, vp.Ax * boxW),
            Height = Math.Max(1, vp.Ay * boxH),
            Opacity = Math.Clamp(media.Opacity ?? 1f, 0f, 1f),
            Matrix = new double[] { vp.Ax * m[0], vp.Ay * m[1], vp.Ax * m[2], vp.Ay * m[3], 0, 0 },
            Png = png
        };
        return true;
    }

    /// <summary>把位图裁到目标宽高比（居中）；已同比例或无效时返回 null。</summary>
    private static Int32Rect? AspectCropRect(double iw, double ih, double targetW, double targetH)
    {
        if (!(iw > 0) || !(ih > 0) || !(targetW > 0) || !(targetH > 0)) return null;
        double ar = targetW / targetH, src = iw / ih;
        if (Math.Abs(ar - src) < 1e-6) return null;
        if (src > ar)
        {
            int cw = (int)Math.Round(ih * ar);
            if (cw < 1 || cw >= iw) return null;
            return new Int32Rect((int)((iw - cw) / 2), 0, cw, (int)ih);
        }
        else
        {
            int ch = (int)Math.Round(iw / ar);
            if (ch < 1 || ch >= ih) return null;
            return new Int32Rect(0, (int)((ih - ch) / 2), (int)iw, ch);
        }
    }

    /// <summary>EXTRA-10：mimeType 白名单（PNG/JPEG/SVG）与内容魔数一致性。</summary>
    private static bool MatchesMimeMagic(string mime, byte[] bytes)
    {
        switch (mime)
        {
            case "image/png":
                return bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
                    && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;
            case "image/jpeg":
                return bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;
            case "image/svg+xml":
                // 头部（跳过 BOM/空白/XML 声明与注释）应出现 <svg 根元素
                string head = System.Text.Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 4096))
                    .TrimStart('﻿', ' ', '\t', '\r', '\n');
                return head.Contains("<svg", StringComparison.OrdinalIgnoreCase);
            default:
                return false;   // 不认识的 mimeType：资源视为不可用
        }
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
