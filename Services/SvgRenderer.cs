using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using System.Xml.Linq;

namespace InkCanvasForPDF.Services;

/// <summary>安全静态 SVG 渲染（UInk EXTRA-9 / MEDIA-7）：
/// 只解析静态几何与样式（path/rect/circle/ellipse/line/polyline/polygon + g/svg 分组 + transform），
/// 禁 DTD/外部实体（XmlReaderSettings DtdProcessing=Prohibit + XmlResolver=null），不执行脚本、
/// 不解析外部引用（script/foreignObject/image/use 一律忽略），渲染为 WPF 位图。
/// 用于 UInk 图片 Media 导入与画板「插入媒体」。</summary>
public static class SvgRenderer
{
    private const int MaxOutputSide = 4096;

    /// <summary>把 SVG 字节渲染为位图；targetWidth/targetHeight 任一 &lt;= 0 时用 SVG 自身尺寸。失败返回 null。</summary>
    public static BitmapSource? Render(byte[]? svgBytes, double targetWidth, double targetHeight)
    {
        if (svgBytes == null || svgBytes.Length == 0) return null;
        try
        {
            XDocument doc;
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                IgnoreWhitespace = true
            };
            using (var ms = new MemoryStream(svgBytes, writable: false))
            using (var reader = XmlReader.Create(ms, settings))
                doc = XDocument.Load(reader);
            var root = doc.Root;
            if (root == null || !string.Equals(root.Name.LocalName, "svg", StringComparison.OrdinalIgnoreCase))
                return null;

            double vbX = 0, vbY = 0, vbW = 0, vbH = 0;
            bool hasViewBox = TryParseViewBox(root, out vbX, out vbY, out vbW, out vbH);
            double w = ParseLength(Attr(root, "width")), h = ParseLength(Attr(root, "height"));
            if (hasViewBox)
            {
                if (!(w > 0)) w = vbW;
                if (!(h > 0)) h = vbH;
            }
            else
            {
                if (!(w > 0) || !(h > 0)) return null;
                vbW = w;
                vbH = h;
            }
            if (!(w > 0) || !(h > 0) || !(vbW > 0) || !(vbH > 0)) return null;

            double outW = targetWidth > 0 ? targetWidth : w;
            double outH = targetHeight > 0 ? targetHeight : h;
            if (!(outW > 0) || !(outH > 0)) return null;
            // 输出像素上限（防超大位图内存炸弹）
            double clamp = Math.Min(1.0, MaxOutputSide / Math.Max(outW, outH));
            int pw = Math.Max(1, (int)Math.Ceiling(outW * clamp));
            int ph = Math.Max(1, (int)Math.Ceiling(outH * clamp));

            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                double sx = outW / vbW * clamp, sy = outH / vbH * clamp;
                var baseM = new Matrix(sx, 0, 0, sy, -vbX * sx, -vbY * sy);
                RenderNode(root, dc, baseM, new SvgStyle(), 0);
            }
            var rtb = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            rtb.Freeze();
            return rtb;
        }
        catch (Exception ex)
        {
            App.Log("SvgRenderer", ex);
            return null;
        }
    }

    // ────────────────────────── 样式继承 ──────────────────────────

    private sealed class SvgStyle
    {
        public bool FillSet;
        public Color? FillColor = Colors.Black;
        public double FillOpacity = 1;
        public bool StrokeSet;
        public Color? StrokeColor;
        public double StrokeOpacity = 1;
        public double StrokeWidth = 1;
        public double[]? DashArray;
        public int LineCap;     // 0 butt 1 round 2 square
        public int LineJoin;    // 0 miter 1 round 2 bevel
        public double Opacity = 1;
        public Color Color = Colors.Black;

        public SvgStyle Clone() => (SvgStyle)MemberwiseClone();
    }

    private static void ApplyStyle(SvgStyle s, XElement el)
    {
        // 属性 + style="k:v;..." 合并（style 优先）
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var attr in el.Attributes())
            map[attr.Name.LocalName] = attr.Value;
        string? styleText = Attr(el, "style");
        if (!string.IsNullOrEmpty(styleText))
        {
            foreach (var part in styleText!.Split(';'))
            {
                int colon = part.IndexOf(':');
                if (colon <= 0) continue;
                string k = part[..colon].Trim();
                string v = part[(colon + 1)..].Trim();
                if (k.Length > 0) map[k] = v;
            }
        }
        string? Get(string k) => map.TryGetValue(k, out var v) ? v : null;

        var colorText = Get("color");
        if (!string.IsNullOrEmpty(colorText) && TryParseColor(colorText, out var c)) s.Color = c!.Value;

        var fill = Get("fill");
        if (fill != null)
        {
            s.FillSet = true;
            s.FillColor = string.Equals(fill.Trim(), "none", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(fill.Trim(), "transparent", StringComparison.OrdinalIgnoreCase)
                ? null
                : TryParseColor(fill, out var fc) ? fc : s.FillColor;
        }
        var fillOp = Get("fill-opacity");
        if (fillOp != null && TryParseDouble(fillOp, out double fo)) s.FillOpacity = Math.Clamp(fo, 0, 1);

        var stroke = Get("stroke");
        if (stroke != null)
        {
            s.StrokeSet = true;
            s.StrokeColor = string.Equals(stroke.Trim(), "none", StringComparison.OrdinalIgnoreCase)
                ? null
                : TryParseColor(stroke, out var sc) ? sc : s.StrokeColor;
        }
        var strokeOp = Get("stroke-opacity");
        if (strokeOp != null && TryParseDouble(strokeOp, out double so)) s.StrokeOpacity = Math.Clamp(so, 0, 1);
        var sw = Get("stroke-width");
        if (sw != null && TryParseDouble(sw, out double swv) && swv > 0) s.StrokeWidth = swv;
        var dash = Get("stroke-dasharray");
        if (dash != null) s.DashArray = ParseDashArray(dash);
        var cap = Get("stroke-linecap");
        if (cap != null)
            s.LineCap = cap.Trim().ToLowerInvariant() switch { "round" => 1, "square" => 2, _ => 0 };
        var join = Get("stroke-linejoin");
        if (join != null)
            s.LineJoin = join.Trim().ToLowerInvariant() switch { "round" => 1, "bevel" => 2, _ => 0 };
        var op = Get("opacity");
        if (op != null && TryParseDouble(op, out double ov)) s.Opacity = Math.Clamp(ov, 0, 1);
    }

    // ────────────────────────── 节点渲染 ──────────────────────────

    private static void RenderNode(XElement el, DrawingContext dc, Matrix parent, SvgStyle inherited, int depth)
    {
        if (depth > 64) return;   // 嵌套保护
        string name = el.Name.LocalName.ToLowerInvariant();
        // 安全：不渲染脚本/外链/位图/引用
        if (name is "script" or "foreignobject" or "image" or "use" or "defs" or "clippath" or "mask"
            or "symbol" or "marker" or "pattern" or "filter" or "style" or "title" or "desc" or "metadata")
            return;

        var style = inherited.Clone();
        ApplyStyle(style, el);
        Matrix m = parent;
        var tr = Attr(el, "transform");
        if (!string.IsNullOrEmpty(tr) && TryParseTransform(tr!, out var local)) m = local * m;

        if (name is "g" or "svg" or "a")
        {
            foreach (var child in el.Elements())
                RenderNode(child, dc, m, style, depth + 1);
            return;
        }

        Geometry? geo = BuildGeometry(name, el);
        if (geo == null) return;

        // 变换已含在 m 中：直接对几何应用 m（画笔宽度随矩阵缩放）
        var transform = new MatrixTransform(m);
        transform.Freeze();
        geo.Transform = transform;

        Brush? fillBrush = null;
        if (style.FillSet && style.FillColor.HasValue)
        {
            byte a = (byte)Math.Round(255 * Math.Clamp(style.FillOpacity * style.Opacity, 0, 1));
            var c = style.FillColor.Value;
            fillBrush = new SolidColorBrush(Color.FromArgb(a, c.R, c.G, c.B));
            fillBrush.Freeze();
        }
        Pen? pen = null;
        if (style.StrokeSet && style.StrokeColor.HasValue)
        {
            byte a = (byte)Math.Round(255 * Math.Clamp(style.StrokeOpacity * style.Opacity, 0, 1));
            var c = style.StrokeColor.Value;
            double det = Math.Abs(m.M11 * m.M22 - m.M12 * m.M21);
            double scale = det > 0 ? Math.Sqrt(det) : 1.0;
            double width = Math.Max(0.01, style.StrokeWidth * scale);
            var brush = new SolidColorBrush(Color.FromArgb(a, c.R, c.G, c.B));
            brush.Freeze();
            pen = new Pen(brush, width)
            {
                StartLineCap = ToCap(style.LineCap),
                EndLineCap = ToCap(style.LineCap),
                LineJoin = ToJoin(style.LineJoin),
                MiterLimit = 4
            };
            if (style.DashArray is { Length: > 0 })
            {
                var dashes = new List<double>(style.DashArray.Length);
                double sum = 0;
                foreach (var d in style.DashArray)
                {
                    double v = d / Math.Max(1e-6, style.StrokeWidth);
                    dashes.Add(Math.Max(0, v));
                    sum += v;
                }
                if (dashes.Count >= 2 && sum > 0 && dashes.Count % 2 == 0)
                    pen.DashStyle = new DashStyle(dashes, 0);
                else if (dashes.Count == 1 && dashes[0] > 0)
                    pen.DashStyle = new DashStyle(new[] { dashes[0], dashes[0] }, 0);
            }
            pen.Freeze();
        }
        if (fillBrush == null && pen == null) return;
        dc.DrawGeometry(fillBrush, pen, geo);
    }

    private static PenLineCap ToCap(int cap) => cap switch
    {
        1 => PenLineCap.Round,
        2 => PenLineCap.Square,
        _ => PenLineCap.Flat,
    };

    private static PenLineJoin ToJoin(int join) => join switch
    {
        1 => PenLineJoin.Round,
        2 => PenLineJoin.Bevel,
        _ => PenLineJoin.Miter,
    };

    // ────────────────────────── 几何解析 ──────────────────────────

    private static Geometry? BuildGeometry(string name, XElement el)
    {
        try
        {
            switch (name)
            {
                case "rect":
                {
                    double x = ParseLength(Attr(el, "x")), y = ParseLength(Attr(el, "y"));
                    double w = ParseLength(Attr(el, "width")), h = ParseLength(Attr(el, "height"));
                    if (!(w > 0) || !(h > 0)) return null;
                    double rx = ParseLength(Attr(el, "rx")), ry = ParseLength(Attr(el, "ry"));
                    if (rx > 0 || ry > 0)
                    {
                        if (!(rx > 0)) rx = ry;
                        if (!(ry > 0)) ry = rx;
                        rx = Math.Min(rx, w / 2);
                        ry = Math.Min(ry, h / 2);
                        return new RectangleGeometry(new Rect(x, y, w, h), rx, ry);
                    }
                    return new RectangleGeometry(new Rect(x, y, w, h));
                }
                case "circle":
                {
                    double cx = ParseLength(Attr(el, "cx")), cy = ParseLength(Attr(el, "cy"));
                    double r = ParseLength(Attr(el, "r"));
                    if (!(r > 0)) return null;
                    return new EllipseGeometry(new Point(cx, cy), r, r);
                }
                case "ellipse":
                {
                    double cx = ParseLength(Attr(el, "cx")), cy = ParseLength(Attr(el, "cy"));
                    double rx = ParseLength(Attr(el, "rx")), ry = ParseLength(Attr(el, "ry"));
                    if (!(rx > 0) || !(ry > 0)) return null;
                    return new EllipseGeometry(new Point(cx, cy), rx, ry);
                }
                case "line":
                {
                    double x1 = ParseLength(Attr(el, "x1")), y1 = ParseLength(Attr(el, "y1"));
                    double x2 = ParseLength(Attr(el, "x2")), y2 = ParseLength(Attr(el, "y2"));
                    return new LineGeometry(new Point(x1, y1), new Point(x2, y2));
                }
                case "polyline":
                case "polygon":
                {
                    var pts = ParsePoints(Attr(el, "points"));
                    if (pts.Count < 2) return null;
                    var sg = new StreamGeometry();
                    using (var ctx = sg.Open())
                    {
                        ctx.BeginFigure(pts[0], isFilled: name == "polygon", isClosed: name == "polygon");
                        for (int i = 1; i < pts.Count; i++) ctx.LineTo(pts[i], true, false);
                    }
                    sg.Freeze();
                    return sg;
                }
                case "path":
                {
                    string? d = Attr(el, "d");
                    if (string.IsNullOrWhiteSpace(d)) return null;
                    var g = Geometry.Parse(d!.Trim());
                    if (g != null) g.Freeze();
                    return g;
                }
                default:
                    return null;
            }
        }
        catch
        {
            return null;   // 单个畸形元素忽略，不影响整图
        }
    }

    private static List<Point> ParsePoints(string? text)
    {
        var list = new List<Point>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        var nums = ParseNumberList(text!);
        for (int i = 0; i + 1 < nums.Count; i += 2) list.Add(new Point(nums[i], nums[i + 1]));
        return list;
    }

    private static double[] ParseDashArray(string text)
    {
        var nums = ParseNumberList(text);
        var arr = new double[nums.Count];
        for (int i = 0; i < arr.Length; i++) arr[i] = nums[i];
        return arr;
    }

    private static List<double> ParseNumberList(string text)
    {
        var list = new List<double>();
        int i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && (char.IsWhiteSpace(text[i]) || text[i] == ',')) i++;
            if (i >= text.Length) break;
            int start = i;
            if (text[i] == '+' || text[i] == '-') i++;
            while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '.')) i++;
            if (i < text.Length && (text[i] == 'e' || text[i] == 'E'))
            {
                int save = i;
                i++;
                if (i < text.Length && (text[i] == '+' || text[i] == '-')) i++;
                if (i < text.Length && char.IsDigit(text[i]))
                {
                    while (i < text.Length && char.IsDigit(text[i])) i++;
                }
                else i = save;
            }
            if (i > start && double.TryParse(text[start..i], NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                list.Add(v);
            else i = start + 1;
        }
        return list;
    }

    // ────────────────────────── 属性/变换/颜色 ──────────────────────────

    private static string? Attr(XElement el, string name)
    {
        var a = el.Attribute(name);
        if (a != null) return a.Value;
        foreach (var attr in el.Attributes())
            if (string.Equals(attr.Name.LocalName, name, StringComparison.OrdinalIgnoreCase)) return attr.Value;
        return null;
    }

    private static bool TryParseViewBox(XElement root, out double x, out double y, out double w, out double h)
    {
        x = y = w = h = 0;
        var vb = Attr(root, "viewBox");
        if (string.IsNullOrWhiteSpace(vb)) return false;
        var nums = ParseNumberList(vb!);
        if (nums.Count != 4 || !(nums[2] > 0) || !(nums[3] > 0)) return false;
        x = nums[0]; y = nums[1]; w = nums[2]; h = nums[3];
        return true;
    }

    private static double ParseLength(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        string s = text!.Trim();
        // 去掉常见单位
        int end = 0;
        while (end < s.Length && (char.IsDigit(s[end]) || s[end] == '.' || s[end] == '+' || s[end] == '-' ||
                                  s[end] == 'e' || s[end] == 'E')) end++;
        if (end == 0) return 0;
        if (double.TryParse(s[..end], NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
            return double.IsFinite(v) ? v : 0;
        return 0;
    }

    private static bool TryParseDouble(string? text, out double v)
    {
        v = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        return double.TryParse(text!.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && double.IsFinite(v);
    }

    private static bool TryParseTransform(string text, out Matrix m)
    {
        m = Matrix.Identity;
        int i = 0;
        bool any = false;
        while (i < text.Length)
        {
            while (i < text.Length && (char.IsWhiteSpace(text[i]) || text[i] == ',')) i++;
            if (i >= text.Length) break;
            int nameStart = i;
            while (i < text.Length && char.IsLetter(text[i])) i++;
            string fn = text[nameStart..i].ToLowerInvariant();
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i >= text.Length || text[i] != '(') break;
            int close = text.IndexOf(')', i);
            if (close < 0) break;
            string argText = text[(i + 1)..close];
            i = close + 1;
            var a = ParseNumberList(argText);
            Matrix t = Matrix.Identity;
            switch (fn)
            {
                case "translate":
                    if (a.Count >= 1) t = new Matrix(1, 0, 0, 1, a[0], a.Count >= 2 ? a[1] : 0);
                    break;
                case "scale":
                    if (a.Count >= 1) t = new Matrix(a[0], 0, 0, a.Count >= 2 ? a[1] : a[0], 0, 0);
                    break;
                case "rotate":
                    if (a.Count >= 1)
                    {
                        double rad = a[0] * Math.PI / 180.0;
                        double cos = Math.Cos(rad), sin = Math.Sin(rad);
                        t = new Matrix(cos, sin, -sin, cos, 0, 0);
                        if (a.Count >= 3)
                        {
                            var cx = a[1]; var cy = a[2];
                            t.OffsetX = cx - cos * cx + sin * cy;
                            t.OffsetY = cy - sin * cx - cos * cy;
                        }
                    }
                    break;
                case "matrix":
                    if (a.Count >= 6) t = new Matrix(a[0], a[1], a[2], a[3], a[4], a[5]);
                    break;
                case "skewx":
                    if (a.Count >= 1) t = new Matrix(1, 0, Math.Tan(a[0] * Math.PI / 180.0), 1, 0, 0);
                    break;
                case "skewy":
                    if (a.Count >= 1) t = new Matrix(1, Math.Tan(a[0] * Math.PI / 180.0), 0, 1, 0, 0);
                    break;
            }
            m = m * t;
            any = true;
        }
        return any;
    }

    private static bool TryParseColor(string? text, out Color? color)
    {
        color = null;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string s = text!.Trim().ToLowerInvariant();
        if (s.StartsWith('#'))
        {
            string hex = s[1..];
            if (hex.Length == 3)
                hex = new string(new[] { hex[0], hex[0], hex[1], hex[1], hex[2], hex[2] });
            if (hex.Length == 6 && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb))
            {
                color = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
                return true;
            }
            return false;
        }
        if (s.StartsWith("rgb"))
        {
            int open = s.IndexOf('('), close = s.IndexOf(')');
            if (open < 0 || close <= open) return false;
            var parts = s[(open + 1)..close].Split(',');
            if (parts.Length < 3) return false;
            if (TryParseChannel(parts[0], out byte r) && TryParseChannel(parts[1], out byte g) && TryParseChannel(parts[2], out byte b))
            {
                color = Color.FromRgb(r, g, b);
                return true;
            }
            return false;
        }
        if (s == "currentcolor") { color = null; return true; }
        if (NamedColors.TryGetValue(s, out var nc)) { color = nc; return true; }
        try
        {
            if (ColorConverter.ConvertFromString(s) is Color c) { color = c; return true; }
        }
        catch { /* 忽略 */ }
        return false;
    }

    private static bool TryParseChannel(string text, out byte v)
    {
        v = 0;
        string t = text.Trim();
        if (t.EndsWith('%') && double.TryParse(t[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
        {
            v = (byte)Math.Clamp(Math.Round(pct * 2.55), 0, 255);
            return true;
        }
        if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
        {
            v = (byte)Math.Clamp(Math.Round(d), 0, 255);
            return true;
        }
        return false;
    }

    private static readonly Dictionary<string, Color> NamedColors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["black"] = Colors.Black, ["white"] = Colors.White, ["red"] = Colors.Red, ["green"] = Colors.Green,
        ["blue"] = Colors.Blue, ["yellow"] = Colors.Yellow, ["cyan"] = Colors.Cyan, ["magenta"] = Colors.Magenta,
        ["gray"] = Colors.Gray, ["grey"] = Colors.Gray, ["orange"] = Colors.Orange, ["purple"] = Colors.Purple,
        ["pink"] = Colors.Pink, ["brown"] = Colors.Brown, ["navy"] = Colors.Navy, ["teal"] = Colors.Teal,
        ["lime"] = Colors.Lime, ["silver"] = Colors.Silver, ["maroon"] = Colors.Maroon, ["olive"] = Colors.Olive,
        ["aqua"] = Colors.Aqua, ["fuchsia"] = Colors.Fuchsia, ["transparent"] = Colors.Transparent,
    };
}
