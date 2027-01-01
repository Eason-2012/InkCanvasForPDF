using System;
using System.Collections.Generic;
using MessagePack;

namespace InkCanvasForPDF.Services.UInk;

/// <summary>UInk 1.1 块解码与容错回退（参考 community UInkMetadataDecoder / UInkContentDecoder / UInkShapeDecoder）。</summary>
internal sealed class UInkDecoder
{
    private readonly UInkReadResult result;
    internal UInkDecoder(UInkReadResult result) => this.result = result;

    private static readonly UInkSchema ExtKeys = new(1, "type name explanation devices workspaces extra");
    private static readonly UInkSchema DeviceKeys = new(2, "guid deviceType name hardware x y width height parentDeviceGuid zIndex extra");
    private static readonly UInkSchema WorkspaceKeys = new(2, "guid workspaceType name parentWorkspaceGuid hostId currentPageIndex extra");
    private static readonly UInkSchema CanvasKeys = new(4, "type pageGuid pageIndex layerIndex pageNumber layerNumber workspaceGuid deviceGuid viewport background pageState pageKind binding slideId extra");
    private static readonly UInkSchema ViewportKeys = new(3, "x y scale");
    private static readonly UInkSchema BackgroundKeys = new(1, "color pattern");
    private static readonly UInkSchema ColorKeys = new(1, "fallback space components");
    private static readonly UInkSchema InkKeys = new(8, "type contentId undoId inkType color opacity texture points nib cap renderOnlyWhenLatest extra");
    private static readonly UInkSchema PointKeys = new(3, "x y width color opacity");
    private static readonly UInkSchema NibKeys = new(0, "shape aspect orientation");
    private static readonly UInkSchema ShapeKeys = new(5, "type contentId undoId shapeType geometry stroke fill object renderOnlyWhenLatest extra");
    private static readonly UInkSchema LineKeys = new(1, "points");
    private static readonly UInkSchema RectKeys = new(4, "centerX centerY width height rotation cornerRadiusX cornerRadiusY");
    private static readonly UInkSchema SquareKeys = new(3, "centerX centerY size rotation");
    private static readonly UInkSchema CircleKeys = new(3, "centerX centerY radius");
    private static readonly UInkSchema StrokeKeys = new(3, "color width opacity dashArray dashOffset startMarker endMarker lineCap lineJoin");
    private static readonly UInkSchema FillKeys = new(3, "color opacity fillType");
    private static readonly UInkSchema ObjectKeys = new(0, "id revision preset partCount transform ref partIndex construction style aux");
    private static readonly UInkSchema MediaKeys = new(5, "type contentId undoId path mimeType width height transform opacity fit crop pageCount pageIndex autoplay loop volume startTime playbackRate extra");
    private static readonly UInkSchema CropKeys = new(4, "x y width height");
    private static readonly UInkSchema ClearKeys = new(3, "type contentId undoId extra");
    private static readonly UInkSchema XYKeys = new(2, "x y");

    private UInkFields Fields(UInkValue raw, UInkSchema schema) => new(raw, schema, result);

    private List<UInkValue> ArrayItems(UInkValue raw, int max)
    {
        var list = new List<UInkValue>();
        var r = raw.Reader();
        if (r.NextMessagePackType != MessagePackType.Array) throw new UInkFieldException();
        int n = r.ReadArrayHeader();
        if (n < 0 || n > max) throw new UInkFieldException();
        for (int i = 0; i < n; i++) list.Add(UInkValue.Take(ref r));
        return list;
    }

    private T? Recover<T>(UInkFields f, string name, Func<UInkValue, T> parser, string rule) where T : class
    {
        if (!f[name].Present) return null;
        try { return parser(f[name]); }
        catch (Exception ex) when (ex is not UInkDuplicateKey && UInkErrors.IsFieldError(ex))
        {
            result.Note(rule, false);
            return null;
        }
    }

    internal int Type(UInkValue raw)
    {
        // 只探测顶层 map 的 type 键；其它键静默跳过（不记 TYPE-8，避免预探测污染诊断）
        var r = raw.Reader();
        if (r.NextMessagePackType != MessagePackType.Map) throw new UInkFieldException();
        int n = r.ReadMapHeader();
        bool seen = false;
        int type = 0;
        for (int i = 0; i < n; i++)
        {
            if (r.NextMessagePackType != MessagePackType.String)
            {
                r.Skip();
                continue;
            }
            string key = r.ReadString() ?? "";
            if (key == "type")
            {
                if (seen) throw new UInkDuplicateKey();
                seen = true;
                type = UInkNumeric.Int32(ref r);
            }
            else r.Skip();
        }
        if (!seen) throw new UInkFieldException();
        return type;
    }

    // ────────────────────────── Header / Extension ──────────────────────────

    internal UInkHeader Header(UInkValue raw)
    {
        var r = raw.Reader();
        if (r.NextMessagePackType != MessagePackType.Array) throw new UInkFieldException();
        int n = r.ReadArrayHeader();
        if (n != 7) throw new UInkFieldException();
        ulong type = UInkNumeric.Unsigned(ref r);
        if (type != 0) throw new UInkFieldException();
        ulong version = UInkNumeric.Unsigned(ref r);
        if (version < 10 || version > 19) throw new UInkFieldException();
        if (r.NextMessagePackType != MessagePackType.String) throw new UInkFieldException();
        string guid = r.ReadString() ?? throw new UInkFieldException();
        if (guid.Length != 36 || !Guid.TryParseExact(guid, "D", out _)) throw new UInkFieldException();
        uint deviceNum = (uint)UInkNumeric.Unsigned(ref r, uint.MaxValue);
        uint workspaceNum = (uint)UInkNumeric.Unsigned(ref r, uint.MaxValue);
        uint pageNum = (uint)UInkNumeric.Unsigned(ref r, uint.MaxValue);
        ulong time = UInkNumeric.Unsigned(ref r);
        return new UInkHeader
        {
            Type = 0,
            Version = (ushort)version,
            Guid = guid.ToLowerInvariant(),
            DeviceNum = deviceNum,
            WorkspaceNum = workspaceNum,
            PageNum = pageNum,
            Time = time
        };
    }

    internal UInkHeaderExtension Extension(UInkValue raw)
    {
        var f = Fields(raw, ExtKeys);
        if (f["type"].Int() != 1) throw new UInkFieldException();
        var ext = new UInkHeaderExtension { Name = f.Text("name"), Explanation = f.Text("explanation") };
        if (f["devices"].Present)
        {
            var list = new List<UInkDevice>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in ArrayItems(f["devices"], 256))
            {
                try
                {
                    var d = Device(item);
                    // HEXT-2：注册表内 guid 不得重复；重复时保留首个，丢弃后续并告警（HEXT-13）
                    if (!seen.Add(d.Guid)) { result.Note("HEXT-13", false); continue; }
                    list.Add(d);
                }
                catch (Exception ex) when (UInkErrors.IsFieldError(ex)) { result.Note(ex is UInkDuplicateKey ? "TYPE-7" : "HEXT-13", false); }
            }
            ext.Devices = list;
        }
        if (f["workspaces"].Present)
        {
            var list = new List<UInkWorkspace>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in ArrayItems(f["workspaces"], 256))
            {
                try
                {
                    var w = Workspace(item);
                    if (!seen.Add(w.Guid)) { result.Note("HEXT-13", false); continue; }
                    list.Add(w);
                }
                catch (Exception ex) when (UInkErrors.IsFieldError(ex)) { result.Note(ex is UInkDuplicateKey ? "TYPE-7" : "HEXT-13", false); }
            }
            ext.Workspaces = list;
        }
        ext.Extra = UInkFields.Strings(f["extra"], false, result);
        return ext;
    }

    private UInkDevice Device(UInkValue raw)
    {
        var f = Fields(raw, DeviceKeys);
        string guid = f["guid"].GuidText();
        int deviceType = f["deviceType"].Int();
        var d = new UInkDevice
        {
            Guid = guid,
            DeviceType = deviceType,
            Name = f.Text("name"),
            Extra = UInkFields.Strings(f["extra"], false, result)
        };
        if (deviceType == (int)UInkDeviceType.Window)
        {
            d.ParentDeviceGuid = f.Text("parentDeviceGuid") ?? throw new UInkFieldException();
            d.WindowX = f.Float("x") ?? throw new UInkFieldException();
            d.WindowY = f.Float("y") ?? throw new UInkFieldException();
            d.WindowWidth = f.Float("width") ?? throw new UInkFieldException();
            d.WindowHeight = f.Float("height") ?? throw new UInkFieldException();
            d.ZIndex = f.UInt("zIndex") ?? throw new UInkFieldException();
            if (!(d.WindowWidth > 0) || !(d.WindowHeight > 0)) throw new UInkFieldException();
        }
        else if (deviceType == (int)UInkDeviceType.Display)
        {
            d.DisplayX = f.Int("x") ?? throw new UInkFieldException();
            d.DisplayY = f.Int("y") ?? throw new UInkFieldException();
            d.DisplayWidth = f.UInt("width") ?? throw new UInkFieldException();
            d.DisplayHeight = f.UInt("height") ?? throw new UInkFieldException();
            if (d.DisplayWidth == 0 || d.DisplayHeight == 0) throw new UInkFieldException();
        }
        else
        {
            // DEV-8 / FILE-21：不认识的 deviceType（含负数）→ 当作本次加载的临时根显示区域，几何字段容错
            result.Note("DEV-8", false);
            d.DeviceType = (int)UInkDeviceType.Display;
            d.DisplayX = OptInt(f, "x") ?? 0;
            d.DisplayY = OptInt(f, "y") ?? 0;
            uint dw = OptUInt(f, "width") ?? 0, dh = OptUInt(f, "height") ?? 0;
            d.DisplayWidth = dw > 0 ? dw : 1;
            d.DisplayHeight = dh > 0 ? dh : 1;
        }
        return d;
    }

    private static int? OptInt(UInkFields f, string name)
    {
        try { return f.Int(name); }
        catch (Exception ex) when (UInkErrors.IsFieldError(ex)) { return null; }
    }

    private static uint? OptUInt(UInkFields f, string name)
    {
        try { return f.UInt(name); }
        catch (Exception ex) when (UInkErrors.IsFieldError(ex)) { return null; }
    }

    private UInkWorkspace Workspace(UInkValue raw)
    {
        var f = Fields(raw, WorkspaceKeys);
        return new UInkWorkspace
        {
            Guid = f["guid"].GuidText(),
            WorkspaceType = f["workspaceType"].Int(),
            Name = f.Text("name"),
            ParentWorkspaceGuid = f.Text("parentWorkspaceGuid"),
            HostId = f.Text("hostId"),
            CurrentPageIndex = f.UInt("currentPageIndex"),
            Extra = UInkFields.Strings(f["extra"], false, result)
        };
    }

    // ────────────────────────── Canvas ──────────────────────────

    internal UInkCanvas Canvas(UInkValue raw)
    {
        var f = Fields(raw, CanvasKeys);
        if (f["type"].Int() != 2) throw new UInkFieldException();
        var canvas = new UInkCanvas
        {
            PageGuid = f["pageGuid"].GuidText(),
            PageIndex = f["pageIndex"].UInt(),
            LayerIndex = f["layerIndex"].UInt(),
            PageNumber = f.UInt("pageNumber") ?? 0,
            LayerNumber = f.UInt("layerNumber") ?? 0,
            WorkspaceGuid = OptionalGuid(f.Text("workspaceGuid")),
            DeviceGuid = OptionalGuid(f.Text("deviceGuid")),
            PageState = f.Int("pageState"),
            PageKind = f.Int("pageKind"),
            Binding = f.Int("binding"),
            SlideId = f.Int("slideId"),
            Extra = UInkFields.Strings(f["extra"], false, result)
        };
        canvas.Viewport = Recover(f, "viewport", Viewport, "CANVAS-22");
        canvas.Background = Recover(f, "background", Background, "FILE-19");
        // CANVAS-8：页面元数据与 viewport 只能写在第 0 层，其他图层出现时忽略并报告警告
        if (canvas.LayerIndex > 0 && (canvas.Viewport != null || canvas.Background != null ||
            canvas.PageState.HasValue || canvas.PageKind.HasValue || canvas.Binding.HasValue))
        {
            canvas.Viewport = null;
            canvas.Background = null;
            canvas.PageState = null;
            canvas.PageKind = null;
            canvas.Binding = null;
            result.Note("CANVAS-8", false);
        }
        return canvas;
    }

    private static string OptionalGuid(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s.Length == 36 && Guid.TryParseExact(s, "D", out _)) return s.ToLowerInvariant();
        throw new UInkFieldException();
    }

    private UInkViewport Viewport(UInkValue raw)
    {
        var f = Fields(raw, ViewportKeys);
        float x = f["x"].Float(), y = f["y"].Float(), scale = f["scale"].Float();
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(scale) || scale <= 0) throw new UInkFieldException();
        return new UInkViewport { X = x, Y = y, Scale = scale };
    }

    private UInkBackground Background(UInkValue raw)
    {
        var f = Fields(raw, BackgroundKeys);
        var bg = new UInkBackground { Color = Color(f["color"]), Pattern = f.Int("pattern") };
        if (bg.Pattern.HasValue && (bg.Pattern.Value < 0 || bg.Pattern.Value > 2))
        {
            result.Note("CANVAS-9", false);
            bg.Pattern = 0;
        }
        return bg;
    }

    private UInkColor Color(UInkValue raw)
    {
        var f = Fields(raw, ColorKeys);
        uint rgb = f["fallback"].UInt();
        if (rgb > 0xffffff) result.Note("COLOR-3", false);
        var color = new UInkColor { Fallback = rgb & 0xffffff };
        bool hasSpace = f["space"].Present, hasComp = f["components"].Present;
        if (hasSpace || hasComp)
        {
            try
            {
                if (!hasSpace || !hasComp) throw new UInkFieldException();
                string space = f["space"].Text();
                var components = f["components"].Vector(3);
                if (space != "scrgb" && (space != "srgb" || Array.Exists(components, c => c < 0 || c > 1)))
                    throw new UInkFieldException();
                color.Space = space;
                color.Components = components;
            }
            catch (Exception ex) when (UInkErrors.IsFieldError(ex))
            {
                result.Note("COLOR-2", false);
            }
        }
        return color;
    }

    // ────────────────────────── 内容块分发 ──────────────────────────

    internal UInkBlock? Content(int type, UInkValue raw) => type switch
    {
        3 => Ink(raw),
        4 => Media(raw),
        5 => Shape(raw),
        6 => Clear(raw),
        _ => null
    };

    // ────────────────────────── Ink ──────────────────────────

    private UInkNib Nib(UInkValue raw)
    {
        var f = Fields(raw, NibKeys);
        int shape = f["shape"].Enum(result, 1, "NIB-7") ?? 0;
        int orientation = f["orientation"].Enum(result, 1, "NIB-7") ?? 0;
        var nib = new UInkNib { Shape = shape, Orientation = orientation };
        if (shape == 1)
        {
            if (!f["aspect"].Present) throw new UInkFieldException();
            float aspect = f["aspect"].Float();
            if (!(aspect > 0)) throw new UInkFieldException();
            nib.Aspect = aspect;
        }
        return nib;
    }

    private UInkInk Ink(UInkValue raw)
    {
        var f = Fields(raw, InkKeys);
        if (f["type"].Int() != 3) throw new UInkFieldException();
        var ink = new UInkInk
        {
            ContentId = f["contentId"].UInt(),
            UndoId = f["undoId"].UInt(),
            InkType = f["inkType"].Int(),
            Color = Color(f["color"]),
            Opacity = f["opacity"].Unit(result, "INK-18"),
            Texture = f["texture"].Int(),
            Nib = Recover(f, "nib", Nib, "NIB-6"),
            RenderOnlyWhenLatest = f["renderOnlyWhenLatest"].Present && f["renderOnlyWhenLatest"].Bool(),
            Extra = UInkFields.Strings(f["extra"], false, result)
        };
        if (ink.Nib?.Shape != 1) ink.Cap = f["cap"].Enum(result, 2, "NIB-7");
        if (ink.InkType < 0 || ink.InkType > 3) result.Note("INK-13", false);
        if (ink.Texture != 0) result.Note("INK-14", false);

        var r = f["points"].Reader();
        if (r.NextMessagePackType != MessagePackType.Array) throw new UInkFieldException();
        int n = r.ReadArrayHeader();
        if (n <= 0) throw new UInkFieldException();
        if (n > UInkBlockScanner.MaxContainer || n > UInkBlockScanner.MaxPoints) throw new UInkBudgetException();
        var pts = new UInkPoint[n];
        for (int i = 0; i < n; i++)
        {
            var pv = UInkValue.Take(ref r);
            var pf = new UInkFields(pv, PointKeys, result);
            float x = pf["x"].Float(), y = pf["y"].Float(), width = pf["width"].Float();
            if (!(width > 0)) throw new UInkFieldException();
            if (pf["color"].Present != pf["opacity"].Present) result.Note("INK-12", false);
            pts[i] = new UInkPoint(x, y, width);
        }
        ink.Points = pts;
        return ink;
    }

    // ────────────────────────── Shape ──────────────────────────

    private UInkShape Shape(UInkValue raw)
    {
        var f = Fields(raw, ShapeKeys);
        if (f["type"].Int() != 5) throw new UInkFieldException();
        int type = f["shapeType"].Int();
        var geometry = Geometry(f["geometry"], type);
        var shape = new UInkShape
        {
            ContentId = f["contentId"].UInt(),
            UndoId = f["undoId"].UInt(),
            ShapeType = type,
            Geometry = geometry,
            Stroke = Recover(f, "stroke", v => Stroke(v, type <= 1), "SHAPE-22"),
            Fill = Recover(f, "fill", Fill, "SHAPE-22"),
            RenderOnlyWhenLatest = f["renderOnlyWhenLatest"].Present && f["renderOnlyWhenLatest"].Bool(),
            Extra = UInkFields.Strings(f["extra"], false, result)
        };
        if (type <= 1 && shape.Fill != null)
        {
            shape.Fill = null;
            result.Note("SHAPE-4", false);
        }
        if (shape.Stroke == null && shape.Fill == null) throw new UInkFieldException();
        if (f["object"].Present)
        {
            try { shape.Object = Object(f["object"]); }
            catch (Exception ex) when (ex is not UInkDuplicateKey && UInkErrors.IsFieldError(ex)) { result.Note("SHAPE-14", false); }
        }
        return shape;
    }

    private UInkShapeGeometry Geometry(UInkValue raw, int type)
    {
        switch ((UInkShapeType)type)
        {
            case UInkShapeType.Line:
            case UInkShapeType.Polyline:
            case UInkShapeType.Polygon:
            {
                var lf = Fields(raw, LineKeys);
                var r = lf["points"].Reader();
                if (r.NextMessagePackType != MessagePackType.Array) throw new UInkFieldException();
                int n = r.ReadArrayHeader();
                if (n < 2 || (type == 0 && n != 2) || (type == 6 && n < 3)) throw new UInkFieldException();
                if (n > UInkBlockScanner.MaxContainer || n > UInkBlockScanner.MaxPoints) throw new UInkBudgetException();
                var pts = new List<UInkShapePoint>(n);
                for (int i = 0; i < n; i++)
                {
                    var pv = UInkValue.Take(ref r);
                    var pf = new UInkFields(pv, XYKeys, result);
                    pts.Add(new UInkShapePoint(pf["x"].Float(), pf["y"].Float()));
                }
                return new UInkLineGeometry { Points = pts };
            }
            case UInkShapeType.Square:
            {
                var sf = Fields(raw, SquareKeys);
                return new UInkSquareGeometry
                {
                    CenterX = sf["centerX"].Float(),
                    CenterY = sf["centerY"].Float(),
                    Size = sf["size"].Positive(),
                    Rotation = sf.Float("rotation")
                };
            }
            case UInkShapeType.Circle:
            {
                var cf = Fields(raw, CircleKeys);
                return new UInkCircleGeometry
                {
                    CenterX = cf["centerX"].Float(),
                    CenterY = cf["centerY"].Float(),
                    Radius = cf["radius"].Positive()
                };
            }
            case UInkShapeType.Rectangle:
            case UInkShapeType.Ellipse:
            {
                var rf = Fields(raw, RectKeys);
                var rect = new UInkRectGeometry
                {
                    CenterX = rf["centerX"].Float(),
                    CenterY = rf["centerY"].Float(),
                    Width = rf["width"].Positive(),
                    Height = rf["height"].Positive(),
                    Rotation = rf.Float("rotation")
                };
                if (type == (int)UInkShapeType.Rectangle && (rf["cornerRadiusX"].Present || rf["cornerRadiusY"].Present))
                {
                    try
                    {
                        float cx = rf["cornerRadiusX"].Float(), cy = rf["cornerRadiusY"].Float();
                        if (!((cx == 0 && cy == 0) || (cx > 0 && cy > 0 && cx <= rect.Width / 2.0 && cy <= rect.Height / 2.0)))
                            throw new UInkFieldException();
                        rect.CornerRadiusX = cx;
                        rect.CornerRadiusY = cy;
                    }
                    catch (Exception ex) when (UInkErrors.IsFieldError(ex))
                    {
                        result.Note("SHAPE-3", false);
                    }
                }
                return rect;
            }
            default:
                result.Note("SHAPE-20", false);
                throw new UInkFieldException();
        }
    }

    private UInkStroke Stroke(UInkValue raw, bool markersApply)
    {
        var f = Fields(raw, StrokeKeys);
        var s = new UInkStroke
        {
            Color = Color(f["color"]),
            Width = f["width"].Positive(),
            Opacity = f["opacity"].Unit(result, "SHAPE-23"),
            LineCap = f["lineCap"].Enum(result, 2, "NIB-7"),
            LineJoin = f["lineJoin"].Enum(result, 2, "NIB-7")
        };
        if (markersApply)
        {
            s.StartMarker = f["startMarker"].Enum(result, 1, "SHAPE-21");
            s.EndMarker = f["endMarker"].Enum(result, 1, "SHAPE-21");
        }
        else if (f["startMarker"].Present || f["endMarker"].Present)
        {
            result.Note("SHAPE-9", false);
        }
        try
        {
            s.DashOffset = f.Float("dashOffset");
            if (f["dashArray"].Present)
            {
                var r = f["dashArray"].Reader();
                if (r.NextMessagePackType != MessagePackType.Array) throw new UInkFieldException();
                int n = r.ReadArrayHeader();
                if ((n & 1) != 0) throw new UInkFieldException();
                var dash = new List<float>(n);
                bool positive = false;
                for (int i = 0; i < n; i++)
                {
                    float d = UInkNumeric.Single(ref r);
                    if (d < 0) throw new UInkFieldException();
                    positive |= d > 0;
                    dash.Add(d);
                }
                if (n > 0 && !positive) throw new UInkFieldException();
                s.DashArray = dash;
            }
        }
        catch (Exception ex) when (UInkErrors.IsFieldError(ex))
        {
            s.DashArray = null;
            s.DashOffset = null;
            result.Note("SHAPE-7", false);
        }
        return s;
    }

    private UInkFill Fill(UInkValue raw)
    {
        var f = Fields(raw, FillKeys);
        return new UInkFill
        {
            Color = Color(f["color"]),
            Opacity = f["opacity"].Unit(result, "SHAPE-23"),
            FillType = f["fillType"].Enum(result, 0, "SHAPE-21") ?? 0
        };
    }

    private UInkShapeObject Object(UInkValue raw)
    {
        var f = Fields(raw, ObjectKeys);
        if (f["ref"].Present)
        {
            var part = new UInkShapeObject { Ref = f["ref"].GuidText(), PartIndex = f["partIndex"].UInt() };
            if (part.PartIndex == 0 || f["id"].Present) throw new UInkFieldException();
            return part;
        }
        var head = new UInkShapeObject
        {
            Id = f["id"].GuidText(),
            Revision = f["revision"].ULong(),
            Preset = f.Text("preset"),
            PartCount = f["partCount"].UInt()
        };
        if (head.Id == Guid.Empty.ToString() || head.Revision == 0 || head.PartCount == 0) throw new UInkFieldException();
        if (f["transform"].Present) head.Transform = f["transform"].Vector(6);
        if (f["construction"].Present || f["style"].Present || f["aux"].Present) result.Note("SHAPE-15", false);
        return head;
    }

    // ────────────────────────── Media / Clear ──────────────────────────

    private UInkMedia Media(UInkValue raw)
    {
        var f = Fields(raw, MediaKeys);
        if (f["type"].Int() != 4) throw new UInkFieldException();
        var m = new UInkMedia
        {
            ContentId = f["contentId"].UInt(),
            UndoId = f["undoId"].UInt(),
            Path = f["path"].Text(),
            MimeType = f["mimeType"].Text(),
            Extra = UInkFields.Strings(f["extra"], false, result),
            PageCount = f.UInt("pageCount"),
            PageIndex = f.UInt("pageIndex")
        };
        if (m.Path.Length == 0 || m.MimeType.Length == 0) throw new UInkFieldException();
        bool visual = UInkMedia.IsVisualMime(m.MimeType);
        if (visual || f["width"].Present) m.Width = f["width"].Positive();
        if (visual || f["height"].Present) m.Height = f["height"].Positive();
        if (f["transform"].Present)
        {
            try { m.Transform = f["transform"].Vector(6); }
            catch (Exception ex) when (UInkErrors.IsFieldError(ex))
            {
                m.Transform = UInkMedia.IdentityMatrix();
                result.Note("MEDIA-2", false);
            }
        }
        else if (visual)
        {
            m.Transform = UInkMedia.IdentityMatrix();
            result.Note("MEDIA-2", false);
        }
        if (m.PageCount == 0)
        {
            m.PageCount = null;
            result.Note("MEDIA-9", false);
        }
        if (f["opacity"].Present) m.Opacity = f["opacity"].Unit(result, "MEDIA-12");
        if (f["volume"].Present) m.Volume = f["volume"].Unit(result, "MEDIA-12");
        if (f["loop"].Present) m.Loop = f["loop"].Bool();
        if (f["autoplay"].Present) m.Autoplay = f["autoplay"].Bool();
        if (f["startTime"].Present)
        {
            m.StartTime = f["startTime"].Double();
            if (m.StartTime < 0)
            {
                m.StartTime = 0;
                result.Note("MEDIA-10", false);
            }
        }
        if (f["playbackRate"].Present)
        {
            try { m.PlaybackRate = f["playbackRate"].Positive(); }
            catch (Exception ex) when (UInkErrors.IsFieldError(ex)) { result.Note("MEDIA-10", false); }
        }
        if (f["fit"].Present)
        {
            try { m.Fit = f["fit"].Enum(result, 3, "MEDIA-3") ?? 0; }
            catch (Exception ex) when (UInkErrors.IsFieldError(ex)) { m.Fit = 0; }
        }
        if (f["crop"].Present)
        {
            try
            {
                var cf = Fields(f["crop"], CropKeys);
                m.Crop = new UInkCrop
                {
                    X = cf["x"].Float(),
                    Y = cf["y"].Float(),
                    Width = cf["width"].Positive(),
                    Height = cf["height"].Positive()
                };
            }
            catch (Exception ex) when (UInkErrors.IsFieldError(ex))
            {
                result.Note("MEDIA-3", false);
                m.Crop = null;
            }
        }
        return m;
    }

    private UInkClear Clear(UInkValue raw)
    {
        var f = Fields(raw, ClearKeys);
        if (f["type"].Int() != 6) throw new UInkFieldException();
        return new UInkClear
        {
            ContentId = f["contentId"].UInt(),
            UndoId = f["undoId"].UInt(),
            Extra = UInkFields.Strings(f["extra"], false, result)
        };
    }
}
