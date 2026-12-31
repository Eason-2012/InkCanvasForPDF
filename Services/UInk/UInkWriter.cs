using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MessagePack;

namespace InkCanvasForPDF.Services.UInk;

/// <summary>UInk 1.1 块序列化：TYPE-1 要求字段精确 MessagePack 类型与位宽（参考 community UInkFormatters.cs）。</summary>
internal static class UInkSerializer
{
    private static void WriteStringMap(ref MessagePackWriter w, Dictionary<string, string> map)
    {
        w.WriteMapHeader(map.Count);
        foreach (var kv in map)
        {
            w.Write(kv.Key ?? "");
            w.Write(kv.Value ?? "");
        }
    }

    private static void WriteColor(ref MessagePackWriter w, UInkColor c)
    {
        if (c == null || c.Fallback > 0xffffff) throw new InvalidDataException("COLOR-1：无效的 SDR 颜色");
        bool hasHdr = !string.IsNullOrEmpty(c.Space) && c.Components != null && c.Components.Length == 3;
        w.WriteMapHeader(hasHdr ? 3 : 1);
        w.Write("fallback");
        w.WriteUInt32(c.Fallback);
        if (hasHdr)
        {
            w.Write("space");
            w.Write(c.Space);
            w.Write("components");
            w.WriteArrayHeader(3);
            for (int i = 0; i < 3; i++) w.Write(c.Components![i]);
        }
    }

    private static void WriteViewport(ref MessagePackWriter w, UInkViewport v)
    {
        w.WriteMapHeader(3);
        w.Write("x"); w.Write(v.X);
        w.Write("y"); w.Write(v.Y);
        w.Write("scale"); w.Write(v.Scale);
    }

    private static void WriteBackground(ref MessagePackWriter w, UInkBackground b)
    {
        w.WriteMapHeader(b.Pattern.HasValue ? 2 : 1);
        w.Write("color"); WriteColor(ref w, b.Color);
        if (b.Pattern.HasValue) { w.Write("pattern"); w.WriteInt32(b.Pattern.Value); }
    }

    private static void WriteHardware(ref MessagePackWriter w, UInkHardware h)
    {
        int n = 0;
        if (h.Name != null) n++;
        if (h.Id != null) n++;
        if (h.Identifiers?.Count > 0) n++;
        if (h.PhysicalWidth.HasValue) n++;
        if (h.PhysicalHeight.HasValue) n++;
        if (h.ScaleFactor.HasValue) n++;
        w.WriteMapHeader(n);
        if (h.Name != null) { w.Write("name"); w.Write(h.Name); }
        if (h.Id != null) { w.Write("id"); w.Write(h.Id); }
        if (h.Identifiers?.Count > 0) { w.Write("identifiers"); WriteStringMap(ref w, h.Identifiers); }
        if (h.PhysicalWidth.HasValue) { w.Write("physicalWidth"); w.WriteUInt32(h.PhysicalWidth.Value); }
        if (h.PhysicalHeight.HasValue) { w.Write("physicalHeight"); w.WriteUInt32(h.PhysicalHeight.Value); }
        if (h.ScaleFactor.HasValue) { w.Write("scaleFactor"); w.Write(h.ScaleFactor.Value); }
    }

    private static void WriteDevice(ref MessagePackWriter w, UInkDevice d)
    {
        int n = 2;
        if (d.Name != null) n++;
        if (d.Extra?.Count > 0) n++;
        bool isDisplay = d.DeviceType == (int)UInkDeviceType.Display;
        if (d.Hardware != null) n++;
        if (isDisplay) n += 4; else n += 5;
        w.WriteMapHeader(n);
        w.Write("guid"); w.Write(d.Guid ?? "");
        w.Write("deviceType"); w.WriteInt32(d.DeviceType);
        if (d.Name != null) { w.Write("name"); w.Write(d.Name); }
        if (d.Hardware != null) { w.Write("hardware"); WriteHardware(ref w, d.Hardware); }
        if (isDisplay)
        {
            w.Write("x"); w.WriteInt32(d.DisplayX);
            w.Write("y"); w.WriteInt32(d.DisplayY);
            w.Write("width"); w.WriteUInt32(d.DisplayWidth);
            w.Write("height"); w.WriteUInt32(d.DisplayHeight);
        }
        else
        {
            w.Write("parentDeviceGuid"); w.Write(d.ParentDeviceGuid ?? "");
            w.Write("x"); w.Write(d.WindowX);
            w.Write("y"); w.Write(d.WindowY);
            w.Write("width"); w.Write(d.WindowWidth);
            w.Write("height"); w.Write(d.WindowHeight);
            w.Write("zIndex"); w.WriteUInt32(d.ZIndex);
        }
        if (d.Extra?.Count > 0) { w.Write("extra"); WriteStringMap(ref w, d.Extra); }
    }

    private static void WriteWorkspace(ref MessagePackWriter w, UInkWorkspace ws)
    {
        int n = 2;
        if (!string.IsNullOrEmpty(ws.Name)) n++;
        if (!string.IsNullOrEmpty(ws.ParentWorkspaceGuid)) n++;
        if (!string.IsNullOrEmpty(ws.HostId)) n++;
        if (ws.CurrentPageIndex.HasValue) n++;
        if (ws.Extra != null && ws.Extra.Count > 0) n++;
        w.WriteMapHeader(n);
        w.Write("guid"); w.Write(ws.Guid ?? "");
        w.Write("workspaceType"); w.WriteInt32(ws.WorkspaceType);
        if (!string.IsNullOrEmpty(ws.Name)) { w.Write("name"); w.Write(ws.Name); }
        if (!string.IsNullOrEmpty(ws.ParentWorkspaceGuid)) { w.Write("parentWorkspaceGuid"); w.Write(ws.ParentWorkspaceGuid); }
        if (!string.IsNullOrEmpty(ws.HostId)) { w.Write("hostId"); w.Write(ws.HostId); }
        if (ws.CurrentPageIndex.HasValue) { w.Write("currentPageIndex"); w.WriteUInt32(ws.CurrentPageIndex.Value); }
        if (ws.Extra != null && ws.Extra.Count > 0) { w.Write("extra"); WriteStringMap(ref w, ws.Extra); }
    }

    private static void WriteShapePoint(ref MessagePackWriter w, UInkShapePoint p)
    {
        w.WriteMapHeader(2);
        w.Write("x"); w.Write(p.X);
        w.Write("y"); w.Write(p.Y);
    }

    private static void WriteGeometry(ref MessagePackWriter w, int shapeType, UInkShapeGeometry g)
    {
        switch (shapeType)
        {
            case (int)UInkShapeType.Line:
            case (int)UInkShapeType.Polyline:
            case (int)UInkShapeType.Polygon:
            {
                var line = (UInkLineGeometry)g;
                w.WriteMapHeader(1);
                w.Write("points");
                int count = line.Points.Count;
                if (shapeType == (int)UInkShapeType.Polygon && count > 1 &&
                    line.Points[0].X == line.Points[^1].X && line.Points[0].Y == line.Points[^1].Y) count--;
                w.WriteArrayHeader(count);
                for (int i = 0; i < count; i++) WriteShapePoint(ref w, line.Points[i]);
                break;
            }
            case (int)UInkShapeType.Rectangle:
            case (int)UInkShapeType.Ellipse:
            {
                var rect = (UInkRectGeometry)g;
                int n = 4 + (rect.Rotation.HasValue ? 1 : 0) + (rect.CornerRadiusX.HasValue ? 1 : 0) + (rect.CornerRadiusY.HasValue ? 1 : 0);
                w.WriteMapHeader(n);
                w.Write("centerX"); w.Write(rect.CenterX);
                w.Write("centerY"); w.Write(rect.CenterY);
                w.Write("width"); w.Write(rect.Width);
                w.Write("height"); w.Write(rect.Height);
                if (rect.CornerRadiusX.HasValue) { w.Write("cornerRadiusX"); w.Write(rect.CornerRadiusX.Value); }
                if (rect.CornerRadiusY.HasValue) { w.Write("cornerRadiusY"); w.Write(rect.CornerRadiusY.Value); }
                if (rect.Rotation.HasValue) { w.Write("rotation"); w.Write(rect.Rotation.Value); }
                break;
            }
            case (int)UInkShapeType.Square:
            {
                var sq = (UInkSquareGeometry)g;
                w.WriteMapHeader(sq.Rotation.HasValue ? 4 : 3);
                w.Write("centerX"); w.Write(sq.CenterX);
                w.Write("centerY"); w.Write(sq.CenterY);
                w.Write("size"); w.Write(sq.Size);
                if (sq.Rotation.HasValue) { w.Write("rotation"); w.Write(sq.Rotation.Value); }
                break;
            }
            case (int)UInkShapeType.Circle:
            {
                var ci = (UInkCircleGeometry)g;
                w.WriteMapHeader(3);
                w.Write("centerX"); w.Write(ci.CenterX);
                w.Write("centerY"); w.Write(ci.CenterY);
                w.Write("radius"); w.Write(ci.Radius);
                break;
            }
            default:
                w.WriteMapHeader(0);
                break;
        }
    }

    private static void WriteStroke(ref MessagePackWriter w, UInkStroke s)
    {
        int n = 3;
        if (s.DashArray != null && s.DashArray.Count > 0) n++;
        if (s.DashOffset.HasValue) n++;
        if (s.StartMarker.HasValue) n++;
        if (s.EndMarker.HasValue) n++;
        if (s.LineCap.HasValue) n++;
        if (s.LineJoin.HasValue) n++;
        w.WriteMapHeader(n);
        if (s.LineCap.HasValue) { w.Write("lineCap"); w.WriteInt32(s.LineCap.Value); }
        if (s.LineJoin.HasValue) { w.Write("lineJoin"); w.WriteInt32(s.LineJoin.Value); }
        w.Write("color"); WriteColor(ref w, s.Color);
        w.Write("opacity"); w.Write(s.Opacity);
        w.Write("width"); w.Write(s.Width);
        if (s.DashArray != null && s.DashArray.Count > 0)
        {
            w.Write("dashArray");
            w.WriteArrayHeader(s.DashArray.Count);
            foreach (var f in s.DashArray) w.Write(f);
        }
        if (s.DashOffset.HasValue) { w.Write("dashOffset"); w.Write(s.DashOffset.Value); }
        if (s.StartMarker.HasValue) { w.Write("startMarker"); w.WriteInt32(s.StartMarker.Value); }
        if (s.EndMarker.HasValue) { w.Write("endMarker"); w.WriteInt32(s.EndMarker.Value); }
    }

    private static void WriteFill(ref MessagePackWriter w, UInkFill f)
    {
        w.WriteMapHeader(3);
        w.Write("fillType"); w.WriteInt32(f.FillType);
        w.Write("color"); WriteColor(ref w, f.Color);
        w.Write("opacity"); w.Write(f.Opacity);
    }

    private static void WriteMatrix(ref MessagePackWriter w, float[] matrix)
    {
        if (matrix.Length != 6) throw new InvalidDataException("仿射矩阵应包含六个元素");
        w.WriteArrayHeader(6);
        foreach (float v in matrix) w.Write(v);
    }

    private static void WriteNib(ref MessagePackWriter w, UInkNib nib)
    {
        w.WriteMapHeader(nib.Aspect.HasValue ? 3 : 2);
        w.Write("shape"); w.WriteInt32(nib.Shape);
        w.Write("orientation"); w.WriteInt32(nib.Orientation);
        if (nib.Aspect.HasValue) { w.Write("aspect"); w.Write(nib.Aspect.Value); }
    }

    private static void WriteObject(ref MessagePackWriter w, UInkShapeObject obj)
    {
        if (obj.Ref != null)
        {
            w.WriteMapHeader(2);
            w.Write("ref"); w.Write(obj.Ref);
            w.Write("partIndex"); w.WriteUInt32(obj.PartIndex);
            return;
        }
        int n = 3 + (obj.Preset == null ? 0 : 1) + (obj.Transform == null ? 0 : 1);
        w.WriteMapHeader(n);
        w.Write("id"); w.Write(obj.Id ?? "");
        w.Write("revision"); w.WriteUInt64(obj.Revision);
        w.Write("partCount"); w.WriteUInt32(obj.PartCount);
        if (obj.Preset != null) { w.Write("preset"); w.Write(obj.Preset); }
        if (obj.Transform != null) { w.Write("transform"); WriteMatrix(ref w, obj.Transform); }
    }

    private static void WriteCrop(ref MessagePackWriter w, UInkCrop crop)
    {
        w.WriteMapHeader(4);
        w.Write("x"); w.Write(crop.X);
        w.Write("y"); w.Write(crop.Y);
        w.Write("width"); w.Write(crop.Width);
        w.Write("height"); w.Write(crop.Height);
    }

    // ── 顶层块 ──

    private static void WriteHeader(ref MessagePackWriter w, UInkHeader value)
    {
        w.WriteArrayHeader(7);
        w.WriteUInt16(0);
        w.WriteUInt16(11);
        w.Write(value.Guid ?? "");
        w.WriteUInt32(value.DeviceNum);
        w.WriteUInt32(value.WorkspaceNum);
        w.WriteUInt32(value.PageNum);
        w.WriteUInt64(value.Time);
    }

    private static void WriteExtension(ref MessagePackWriter w, UInkHeaderExtension value)
    {
        int n = 1;
        if (!string.IsNullOrEmpty(value.Name)) n++;
        if (!string.IsNullOrEmpty(value.Explanation)) n++;
        if (value.Devices != null && value.Devices.Count > 0) n++;
        if (value.Workspaces != null && value.Workspaces.Count > 0) n++;
        if (value.Extra != null && value.Extra.Count > 0) n++;
        w.WriteMapHeader(n);
        w.Write("type"); w.WriteUInt16((ushort)UInkBlockType.HeaderExtension);
        if (!string.IsNullOrEmpty(value.Name)) { w.Write("name"); w.Write(value.Name); }
        if (!string.IsNullOrEmpty(value.Explanation)) { w.Write("explanation"); w.Write(value.Explanation); }
        if (value.Devices != null && value.Devices.Count > 0)
        {
            w.Write("devices");
            w.WriteArrayHeader(value.Devices.Count);
            foreach (var d in value.Devices) WriteDevice(ref w, d);
        }
        if (value.Workspaces != null && value.Workspaces.Count > 0)
        {
            w.Write("workspaces");
            w.WriteArrayHeader(value.Workspaces.Count);
            foreach (var ws in value.Workspaces) WriteWorkspace(ref w, ws);
        }
        if (value.Extra != null && value.Extra.Count > 0) { w.Write("extra"); WriteStringMap(ref w, value.Extra); }
    }

    private static void WriteCanvas(ref MessagePackWriter w, UInkCanvas value)
    {
        int n = 6; // type, pageGuid, pageIndex, pageNumber, layerIndex, layerNumber
        if (!string.IsNullOrEmpty(value.WorkspaceGuid)) n++;
        if (!string.IsNullOrEmpty(value.DeviceGuid)) n++;
        if (value.SlideId.HasValue) n++;
        if (value.Viewport != null) n++;
        if (value.Extra != null && value.Extra.Count > 0) n++;
        if (value.PageKind.HasValue) n++;
        if (value.PageState.HasValue) n++;
        if (value.Binding.HasValue) n++;
        if (value.Background != null) n++;
        w.WriteMapHeader(n);
        w.Write("type"); w.WriteUInt16((ushort)UInkBlockType.Canvas);
        if (!string.IsNullOrEmpty(value.WorkspaceGuid)) { w.Write("workspaceGuid"); w.Write(value.WorkspaceGuid); }
        if (!string.IsNullOrEmpty(value.DeviceGuid)) { w.Write("deviceGuid"); w.Write(value.DeviceGuid); }
        w.Write("pageGuid"); w.Write(value.PageGuid ?? "");
        if (value.PageKind.HasValue) { w.Write("pageKind"); w.WriteInt32(value.PageKind.Value); }
        if (value.PageState.HasValue) { w.Write("pageState"); w.WriteInt32(value.PageState.Value); }
        if (value.Binding.HasValue) { w.Write("binding"); w.WriteInt32(value.Binding.Value); }
        if (value.Background != null) { w.Write("background"); WriteBackground(ref w, value.Background); }
        w.Write("pageIndex"); w.WriteUInt32(value.PageIndex);
        w.Write("pageNumber"); w.WriteUInt32(value.PageNumber);
        w.Write("layerIndex"); w.WriteUInt32(value.LayerIndex);
        w.Write("layerNumber"); w.WriteUInt32(value.LayerNumber);
        if (value.SlideId.HasValue) { w.Write("slideId"); w.WriteInt32(value.SlideId.Value); }
        if (value.Viewport != null) { w.Write("viewport"); WriteViewport(ref w, value.Viewport); }
        if (value.Extra != null && value.Extra.Count > 0) { w.Write("extra"); WriteStringMap(ref w, value.Extra); }
    }

    private static void WriteInk(ref MessagePackWriter w, UInkInk value)
    {
        int n = 8; // type, contentId, undoId, inkType, color, opacity, texture, points
        if (value.RenderOnlyWhenLatest) n++;
        if (value.Extra != null && value.Extra.Count > 0) n++;
        if (value.Nib != null) n++;
        if (value.Cap.HasValue) n++;
        w.WriteMapHeader(n);
        w.Write("type"); w.WriteUInt16((ushort)UInkBlockType.Ink);
        w.Write("contentId"); w.WriteUInt32(value.ContentId);
        w.Write("undoId"); w.WriteUInt32(value.UndoId);
        w.Write("inkType"); w.WriteInt32(value.InkType);
        w.Write("color"); WriteColor(ref w, value.Color);
        w.Write("opacity"); w.Write(value.Opacity);
        w.Write("texture"); w.WriteInt32(value.Texture);
        if (value.Nib != null) { w.Write("nib"); WriteNib(ref w, value.Nib); }
        if (value.Cap.HasValue) { w.Write("cap"); w.WriteInt32(value.Cap.Value); }
        w.Write("points");
        w.WriteArrayHeader(value.Points.Length);
        for (int i = 0; i < value.Points.Length; i++)
        {
            var p = value.Points[i];
            w.WriteMapHeader(3);
            w.Write("x"); w.Write(p.X);
            w.Write("y"); w.Write(p.Y);
            w.Write("width"); w.Write(p.Width);
        }
        if (value.RenderOnlyWhenLatest) { w.Write("renderOnlyWhenLatest"); w.Write(true); }
        if (value.Extra != null && value.Extra.Count > 0) { w.Write("extra"); WriteStringMap(ref w, value.Extra); }
    }

    private static void WriteShape(ref MessagePackWriter w, UInkShape value)
    {
        int n = 5;
        if (value.Stroke != null) n++;
        if (value.Fill != null) n++;
        if (value.RenderOnlyWhenLatest) n++;
        if (value.Extra != null && value.Extra.Count > 0) n++;
        if (value.Object != null) n++;
        w.WriteMapHeader(n);
        w.Write("type"); w.WriteUInt16((ushort)UInkBlockType.Shape);
        w.Write("contentId"); w.WriteUInt32(value.ContentId);
        w.Write("undoId"); w.WriteUInt32(value.UndoId);
        w.Write("shapeType"); w.WriteInt32(value.ShapeType);
        if (value.Object != null) { w.Write("object"); WriteObject(ref w, value.Object); }
        w.Write("geometry"); WriteGeometry(ref w, value.ShapeType, value.Geometry!);
        if (value.Stroke != null) { w.Write("stroke"); WriteStroke(ref w, value.Stroke); }
        if (value.Fill != null) { w.Write("fill"); WriteFill(ref w, value.Fill); }
        if (value.RenderOnlyWhenLatest) { w.Write("renderOnlyWhenLatest"); w.Write(true); }
        if (value.Extra != null && value.Extra.Count > 0) { w.Write("extra"); WriteStringMap(ref w, value.Extra); }
    }

    private static void WriteMedia(ref MessagePackWriter w, UInkMedia value)
    {
        var transform = value.Transform;
        int n = 5; // type, contentId, undoId, path, mimeType
        if (value.Width.HasValue) n++;
        if (value.Height.HasValue) n++;
        if (transform != null) n++;
        if (value.Opacity.HasValue) n++;
        if (value.PageCount > 0) n++;
        if (value.PageIndex.HasValue) n++;
        if (value.Autoplay) n++;
        if (value.Loop) n++;
        if (value.Volume.HasValue && value.Volume.Value != 1f) n++;
        if (value.StartTime.HasValue && value.StartTime.Value != 0) n++;
        if (value.PlaybackRate.HasValue && value.PlaybackRate.Value != 1f) n++;
        if (value.Extra != null && value.Extra.Count > 0) n++;
        if (value.Fit.HasValue) n++;
        if (value.Crop != null) n++;
        w.WriteMapHeader(n);
        w.Write("type"); w.WriteUInt16((ushort)UInkBlockType.Media);
        w.Write("contentId"); w.WriteUInt32(value.ContentId);
        w.Write("undoId"); w.WriteUInt32(value.UndoId);
        if (value.Fit.HasValue) { w.Write("fit"); w.WriteInt32(value.Fit.Value); }
        if (value.Crop != null) { w.Write("crop"); WriteCrop(ref w, value.Crop); }
        w.Write("path"); w.Write(UInkExtraArchive.NormalizeEntryPath(value.Path) ?? throw new InvalidDataException("EXTRA-4：非法资源路径"));
        w.Write("mimeType"); w.Write(value.MimeType ?? "");
        if (value.Width.HasValue) { w.Write("width"); w.Write(value.Width.Value); }
        if (value.Height.HasValue) { w.Write("height"); w.Write(value.Height.Value); }
        if (transform != null) { w.Write("transform"); WriteMatrix(ref w, transform); }
        if (value.Opacity.HasValue) { w.Write("opacity"); w.Write(value.Opacity.Value); }
        if (value.PageCount > 0) { w.Write("pageCount"); w.WriteUInt32(value.PageCount.Value); }
        if (value.PageIndex.HasValue) { w.Write("pageIndex"); w.WriteUInt32(value.PageIndex.Value); }
        if (value.Autoplay) { w.Write("autoplay"); w.Write(true); }
        if (value.Loop) { w.Write("loop"); w.Write(true); }
        if (value.Volume.HasValue && value.Volume.Value != 1f) { w.Write("volume"); w.Write(value.Volume.Value); }
        if (value.StartTime.HasValue && value.StartTime.Value != 0) { w.Write("startTime"); w.Write(value.StartTime.Value); }
        if (value.PlaybackRate.HasValue && value.PlaybackRate.Value != 1f) { w.Write("playbackRate"); w.Write(value.PlaybackRate.Value); }
        if (value.Extra != null && value.Extra.Count > 0) { w.Write("extra"); WriteStringMap(ref w, value.Extra); }
    }

    private static void WriteClear(ref MessagePackWriter w, UInkClear clear)
    {
        bool extra = clear.Extra?.Count > 0;
        w.WriteMapHeader(extra ? 4 : 3);
        w.Write("type"); w.WriteUInt16((ushort)UInkBlockType.Clear);
        w.Write("contentId"); w.WriteUInt32(clear.ContentId);
        w.Write("undoId"); w.WriteUInt32(clear.UndoId);
        if (extra) { w.Write("extra"); WriteStringMap(ref w, clear.Extra!); }
    }

    internal static void WriteBlock(ref MessagePackWriter w, object block)
    {
        switch (block)
        {
            case UInkHeader header: WriteHeader(ref w, header); break;
            case UInkHeaderExtension ext: WriteExtension(ref w, ext); break;
            case UInkCanvas canvas: WriteCanvas(ref w, canvas); break;
            case UInkInk ink: WriteInk(ref w, ink); break;
            case UInkShape shape: WriteShape(ref w, shape); break;
            case UInkMedia media: WriteMedia(ref w, media); break;
            case UInkClear clear: WriteClear(ref w, clear); break;
            default: throw new InvalidDataException("未知的 UInk 块类型");
        }
    }
}

public static class UInkWriter
{
    private static IEnumerable<UInkCanvasRecord> Ordered(UInkDocument doc)
    {
        var ws = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var devices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (doc.HeaderExtension?.Workspaces != null)
            foreach (var w in doc.HeaderExtension.Workspaces) ws.TryAdd(w.Guid, ws.Count);
        if (doc.HeaderExtension?.Devices != null)
            foreach (var d in doc.HeaderExtension.Devices) devices.TryAdd(d.Guid, devices.Count);
        // SAVE-3：按 Workspace 注册顺序 / pageIndex / Device / layerIndex 排序（稳定排序）
        return doc.Canvases
            .OrderBy(c => ws.GetValueOrDefault(c.Canvas.WorkspaceGuid ?? "", int.MaxValue))
            .ThenBy(c => c.Canvas.PageIndex)
            .ThenBy(c => devices.GetValueOrDefault(c.Canvas.DeviceGuid ?? "", int.MaxValue))
            .ThenBy(c => c.Canvas.LayerIndex);
    }

    private static IEnumerable<object> FullBlocks(UInkDocument doc)
    {
        yield return doc.Header;
        if (doc.HeaderExtension != null) yield return doc.HeaderExtension;
        foreach (var rec in Ordered(doc))
        {
            yield return rec.Canvas;
            uint id = 0;
            foreach (var block in rec.Blocks)
            {
                block.ContentId = id++;
                yield return block;
            }
        }
    }

    private static void Prepare(UInkDocument doc)
    {
        foreach (var rec in doc.Canvases)
        {
            uint? previousUndo = null;
            foreach (var block in rec.Blocks)
            {
                if (!previousUndo.HasValue && block.UndoId != 0)
                    throw new InvalidDataException("FILE-15：Canvas 撤回编号应从零开始");
                if (previousUndo.HasValue && block.UndoId < previousUndo.Value)
                    throw new InvalidDataException("FILE-15：undoId 只增不减");
                if (previousUndo.HasValue && block.UndoId == previousUndo.Value &&
                    (block is UInkClear || rec.Blocks[rec.Blocks.IndexOf(block) - 1] is UInkClear))
                    throw new InvalidDataException("CLEAR-4：Clear 必须独占撤回组");
                previousUndo = block.UndoId;
            }
        }
        doc.Header.Type = 0;
        doc.Header.Version = 11;
        (doc.Header.DeviceNum, doc.Header.WorkspaceNum, doc.Header.PageNum) = ComputeStats(doc);
        if (doc.Header.Guid?.Length != 36 || !Guid.TryParseExact(doc.Header.Guid, "D", out _))
            doc.Header.Guid = Guid.NewGuid().ToString("D");
    }

    public static (uint deviceNum, uint workspaceNum, uint pageNum) ComputeStats(UInkDocument doc)
    {
        uint deviceNum = 0, workspaceNum = 0;
        if (doc.HeaderExtension != null)
        {
            deviceNum = (uint)(doc.HeaderExtension.Devices?.Count ?? 0);
            workspaceNum = (uint)(doc.HeaderExtension.Workspaces?.Count ?? 0);
        }
        if (deviceNum == 0) deviceNum = 1;
        if (workspaceNum == 0) workspaceNum = 1;
        var pageGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rec in doc.Canvases)
        {
            var pg = rec.Canvas?.PageGuid;
            if (!string.IsNullOrEmpty(pg)) pageGuids.Add(pg);
        }
        return (deviceNum, workspaceNum, (uint)pageGuids.Count);
    }

    private static void WriteBlocks(Stream stream, IEnumerable<object> blocks)
    {
        var buffer = new ArrayBufferWriter<byte>(64 * 1024);
        var writer = new MessagePackWriter(buffer);
        foreach (var block in blocks)
        {
            UInkSerializer.WriteBlock(ref writer, block);
            writer.Flush();
            if (buffer.WrittenCount >= 64 * 1024)
            {
                stream.Write(buffer.WrittenSpan);
                buffer.Clear();
                writer = new MessagePackWriter(buffer);
            }
        }
        stream.Write(buffer.WrittenSpan);
    }

    private static void WriteTempMain(UInkDocument doc, string tmpMain)
    {
        using var fs = new FileStream(tmpMain, FileMode.Create, FileAccess.Write, FileShare.None);
        WriteBlocks(fs, FullBlocks(doc));
        fs.Flush(true);   // 落盘后再替换，避免掉电/崩溃留下半截主文件
    }

    private static void AtomicReplace(string tmp, string dest)
    {
        if (File.Exists(dest))
        {
            try { File.Replace(tmp, dest, null); return; }
            catch (Exception ex) when (ex is PlatformNotSupportedException or IOException or UnauthorizedAccessException)
            {
                // 回退：同目录内覆盖移动（Windows 上 MoveFileEx 替换）
            }
        }
        File.Move(tmp, dest, overwrite: true);
    }

    /// <summary>完整保存（SAVE-1/2/5 + EXTRA-12..17）：
    /// 临时主文件/临时资源包均校验后，先原子替换资源包（新旧并集，保证旧主文件仍可用），最后原子替换主文件；
    /// 主文件替换成功后再清理不再引用的旧资源；任一步失败都不破坏原文件。</summary>
    public static void Save(UInkDocument doc, string mainPath, IReadOnlyDictionary<string, byte[]>? media)
    {
        Prepare(doc);
        string extraPath = mainPath + ".extra";
        string tmpMain = mainPath + ".tmp";
        string tmpExtra = extraPath + ".tmp";
        string tmpClean = extraPath + ".clean.tmp";
        bool hasMedia = media != null && media.Count > 0;
        try
        {
            WriteTempMain(doc, tmpMain);
            // 校验：完整重新读取临时主文件（Header 必须有效，防止写出损坏文件覆盖原文件）
            var verify = UInkReader.ReadFile(tmpMain);
            if (verify.Status == UInkReadStatus.Rejected || verify.Document == null)
                throw new InvalidDataException("临时 UInk 文件校验失败");

            // EXTRA-13：临时资源包 = 旧主文件资源 ∪ 新资源，保证替换完成前旧主文件仍能找到自己的资源
            var oldEntries = File.Exists(extraPath) ? UInkExtraArchive.TryReadArchive(extraPath) : null;
            var union = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            if (oldEntries != null) foreach (var kv in oldEntries) union[kv.Key] = kv.Value;
            if (hasMedia) foreach (var kv in media!) union[kv.Key] = kv.Value;
            bool needUnionWrite = union.Count > 0;
            if (needUnionWrite)
            {
                using (var fs = new FileStream(tmpExtra, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    UInkExtraArchive.WriteArchive(fs, union);
                    fs.Flush(true);
                }
                var extraVerify = UInkExtraArchive.TryReadArchive(tmpExtra);
                if (extraVerify == null) throw new InvalidDataException("临时 UInk 资源包校验失败");
            }

            // SAVE-5 / EXTRA-15：先替换资源包，最后原子替换主文件
            if (needUnionWrite) AtomicReplace(tmpExtra, extraPath);
            AtomicReplace(tmpMain, mainPath);

            // EXTRA-16：主文件替换成功后再清理不再被引用的旧资源（失败只留冗余，不影响正确性）
            if (!hasMedia)
            {
                if (File.Exists(extraPath))
                {
                    try { File.Delete(extraPath); } catch { /* 清理失败保留冗余资源包，主文件无 Media 不受影响 */ }
                }
            }
            else if (oldEntries != null && oldEntries.Count > 0)
            {
                try
                {
                    using (var fs = new FileStream(tmpClean, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        UInkExtraArchive.WriteArchive(fs, media!);
                        fs.Flush(true);
                    }
                    AtomicReplace(tmpClean, extraPath);
                }
                catch
                {
                    try { if (File.Exists(tmpClean)) File.Delete(tmpClean); } catch { }
                }
            }
        }
        catch
        {
            try { if (File.Exists(tmpMain)) File.Delete(tmpMain); } catch { }
            try { if (File.Exists(tmpExtra)) File.Delete(tmpExtra); } catch { }
            try { if (File.Exists(tmpClean)) File.Delete(tmpClean); } catch { }
            throw;
        }
        finally
        {
            try { if (File.Exists(tmpMain)) File.Delete(tmpMain); } catch { }
            try { if (File.Exists(tmpExtra)) File.Delete(tmpExtra); } catch { }
            try { if (File.Exists(tmpClean)) File.Delete(tmpClean); } catch { }
        }
    }
}
