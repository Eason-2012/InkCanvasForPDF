using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Windows.Ink;

namespace InkCanvasForPDF.Services.UInk;

public sealed class UInkPdfPageData
{
    public int PageIndex;
    public double Width;
    public double Height;
    public StrokeCollection Strokes = new();
}

public sealed class UInkBoardImageData
{
    public double X, Y, Width, Height;
    public double Opacity = 1;
    public double[] Matrix = new double[] { 1, 0, 0, 1, 0, 0 };
    public byte[] Png = Array.Empty<byte>();
}

public sealed class UInkBoardPageData
{
    public int Slot;
    public StrokeCollection Strokes = new();
    public List<UInkBoardImageData> Images = new();
}

public sealed class UInkExportResult
{
    public UInkDocument Document = new();
    public Dictionary<string, byte[]> Media = new();
}

public sealed class UInkImportResult
{
    public Dictionary<int, StrokeCollection> PdfPages = new();
    public Dictionary<int, UInkBoardPageData> BoardPages = new();
    public List<string> Notes = new();
    public int SkippedBlocks;
    public int UnknownBlocks;
    public bool TruncatedOrCorrupted;

    public string NotesSummary()
    {
        var kinds = Notes.Where(n => !string.IsNullOrEmpty(n)).Distinct().ToList();
        if (kinds.Count == 0) return "";
        if (kinds.Count > 8) kinds = kinds.Take(8).ToList();
        return "（部分内容按规范回退：" + string.Join("、", kinds) + "）";
    }
}

/// <summary>UInk 导出/导入的页面与块编排（PDF 端 Presentation + 画板端 Whiteboard）。</summary>
public static class UInkTransfer
{
    /// <summary>PDF 页私有字段：记录该页内容坐标系尺寸（像素），用于在页面尺寸不一致/异构 PDF 间精确还原与归一化映射。</summary>
    public const string PageSizeExtraKey = "icfp:page-size/v1";

    public static UInkExportResult BuildDocument(
        IReadOnlyList<UInkPdfPageData>? pdfPages,
        IReadOnlyList<UInkBoardPageData>? boardPages,
        double boardWidth, double boardHeight, string? pdfName)
    {
        var result = new UInkExportResult();
        var doc = result.Document;
        doc.Header = new UInkHeader
        {
            Type = 0,
            Version = 11,
            Guid = Guid.NewGuid().ToString("D"),
            Time = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };

        double maxW = 1, maxH = 1;
        if (pdfPages != null)
        {
            foreach (var p in pdfPages)
            {
                if (double.IsFinite(p.Width) && p.Width > maxW) maxW = p.Width;
                if (double.IsFinite(p.Height) && p.Height > maxH) maxH = p.Height;
            }
        }
        if (boardPages != null && boardPages.Count > 0)
        {
            if (double.IsFinite(boardWidth) && boardWidth > maxW) maxW = boardWidth;
            if (double.IsFinite(boardHeight) && boardHeight > maxH) maxH = boardHeight;
        }
        double devW = Math.Max(1, Math.Ceiling(maxW));
        double devH = Math.Max(1, Math.Ceiling(maxH));
        var device = new UInkDevice
        {
            Guid = Guid.NewGuid().ToString("D"),
            DeviceType = (int)UInkDeviceType.Display,
            Name = "主显示器",
            DisplayX = 0,
            DisplayY = 0,
            DisplayWidth = (uint)devW,
            DisplayHeight = (uint)devH
        };
        var ext = new UInkHeaderExtension
        {
            Devices = new List<UInkDevice> { device },
            Workspaces = new List<UInkWorkspace>()
        };
        doc.HeaderExtension = ext;

        // PDF 端：PPT 页面场景（workspaceType=2）+ 页码绑定（binding=1）+ viewport（UInk 作者建议的兼容方案）
        // 异构页面（不同宽高/横竖混排）：每页按等比缩放居中放入 Device 视口，并用私有 extra 记录该页原始内容尺寸；
        // 画布坐标保持 = 该 PDF 页内容像素坐标，供本应用往返时精确还原。
        if (pdfPages != null)
        {
            var ws = new UInkWorkspace
            {
                Guid = Guid.NewGuid().ToString("D"),
                WorkspaceType = (int)UInkWorkspaceType.Presentation,
                Name = string.IsNullOrWhiteSpace(pdfName) ? "PDF 批注" : pdfName
            };
            ext.Workspaces.Add(ws);
            foreach (var page in pdfPages.OrderBy(p => p.PageIndex))
            {
                double pw = double.IsFinite(page.Width) && page.Width > 0 ? page.Width : 1;
                double ph = double.IsFinite(page.Height) && page.Height > 0 ? page.Height : 1;
                double s = Math.Min(devW / pw, devH / ph);
                if (!double.IsFinite(s) || s <= 0) s = 1;
                double vx = (pw - devW / s) / 2.0;   // 页面在 Device 视口内居中（可见画布区域大于页面时 x/y 为负）
                double vy = (ph - devH / s) / 2.0;
                var canvas = new UInkCanvas
                {
                    WorkspaceGuid = ws.Guid,
                    DeviceGuid = device.Guid,
                    PageGuid = Guid.NewGuid().ToString("D"),
                    PageIndex = (uint)Math.Max(0, page.PageIndex),
                    PageNumber = (uint)(Math.Max(0, page.PageIndex) + 1),
                    LayerIndex = 0,
                    LayerNumber = 0,
                    Binding = 1,   // PageIndex 绑定：PDF 无幻灯片，不写 slideId（CANVAS-13）
                    Viewport = new UInkViewport
                    {
                        X = (float)vx,
                        Y = (float)vy,
                        Scale = Math.Clamp((float)s, 1e-4f, 1e6f)
                    },
                    Extra = new Dictionary<string, string>
                    {
                        [PageSizeExtraKey] = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{pw:R};{ph:R}")
                    }
                };
                var rec = new UInkCanvasRecord { Canvas = canvas };
                uint undo = 0;
                foreach (Stroke stroke in page.Strokes)
                {
                    var ink = UInkConvert.StrokeToInk(stroke);
                    if (ink == null) continue;
                    ink.UndoId = undo++;
                    rec.Blocks.Add(ink);
                }
                doc.Canvases.Add(rec);
            }
        }

        // 画板端：白板场景（workspaceType=1），图片先于墨迹（位于墨迹下方）
        if (boardPages != null && boardPages.Count > 0)
        {
            var ws = new UInkWorkspace
            {
                Guid = Guid.NewGuid().ToString("D"),
                WorkspaceType = (int)UInkWorkspaceType.Whiteboard,
                Name = "画板"
            };
            ext.Workspaces.Add(ws);
            foreach (var page in boardPages.OrderBy(p => p.Slot))
            {
                int slot = Math.Clamp(page.Slot, 1, 99);
                var canvas = new UInkCanvas
                {
                    WorkspaceGuid = ws.Guid,
                    DeviceGuid = device.Guid,
                    PageGuid = Guid.NewGuid().ToString("D"),
                    PageIndex = (uint)(slot - 1),
                    PageNumber = (uint)slot,
                    LayerIndex = 0,
                    LayerNumber = 0,
                    Viewport = new UInkViewport { X = 0, Y = 0, Scale = 1 }
                };
                var rec = new UInkCanvasRecord { Canvas = canvas };
                uint undo = 0;
                foreach (var img in page.Images)
                {
                    if (img.Png == null || img.Png.Length == 0) continue;
                    string hash = Convert.ToHexString(SHA256.HashData(img.Png)).Substring(0, 16).ToLowerInvariant();
                    string path = "images/" + hash + ".png";
                    var media = UInkConvert.BoardImageToMedia(img, path);
                    media.UndoId = undo++;
                    rec.Blocks.Add(media);
                    if (!result.Media.ContainsKey(path)) result.Media[path] = img.Png;
                }
                foreach (Stroke stroke in page.Strokes)
                {
                    var ink = UInkConvert.StrokeToInk(stroke);
                    if (ink == null) continue;
                    ink.UndoId = undo++;
                    rec.Blocks.Add(ink);
                }
                doc.Canvases.Add(rec);
            }
        }
        return result;
    }

    /// <summary>读取并解析 .uink（+ 同名 .uink.extra 资源包）为 PDF 页墨迹与画板页墨迹/图片。
    /// pdfPageSizes：目标 PDF 各页内容像素尺寸（异构页尺寸归一化映射用；缺省时按文件坐标直用）。</summary>
    public static UInkImportResult? ImportFile(string path, out string? error,
        IReadOnlyList<(double Width, double Height)>? pdfPageSizes = null)
    {
        error = null;
        var read = UInkReader.ReadFile(path);
        if (read.Document == null || read.Status == UInkReadStatus.Rejected)
        {
            error = read.NoteKinds.Contains("IO") ? "文件读取失败" : "不是有效的 UInk 1.1 文件（文件为空或已损坏）";
            return null;
        }
        var doc = read.Document;
        var result = new UInkImportResult
        {
            SkippedBlocks = read.SkippedBlocks,
            UnknownBlocks = read.UnknownBlocks,
            TruncatedOrCorrupted = read.Status == UInkReadStatus.Recovered
        };
        result.Notes.AddRange(read.Notes);

        bool hasMedia = doc.Canvases.Any(c => c.Blocks.Any(b => b is UInkMedia));
        Dictionary<string, byte[]>? extra = null;
        if (hasMedia)
            extra = UInkExtraArchive.TryReadArchive(path + ".extra", n => result.Notes.Add(n));

        // Workspace 注册表（缺失 → 隐式单例 workspaceType=0）
        var workspaces = doc.HeaderExtension?.Workspaces;
        bool explicitWs = workspaces != null && workspaces.Count > 0;
        var wsList = explicitWs
            ? workspaces!.ToList()
            : new List<UInkWorkspace> { new UInkWorkspace { Guid = "", WorkspaceType = 0 } };
        foreach (var w in wsList)
        {
            // FILE-20 / HEXT-14：不认识的 workspaceType 按普通白板加载
            if (w.WorkspaceType != 0 && w.WorkspaceType != 1 && w.WorkspaceType != 2)
            {
                w.WorkspaceType = 1;
                result.Notes.Add("HEXT-14");
            }
        }

        // Device 注册表（核心级回退：只取第一个注册 Device；隐式单例取全部）
        var devices = doc.HeaderExtension?.Devices;
        bool explicitDev = devices != null && devices.Count > 0;
        string firstDev = explicitDev ? devices![0].Guid : "";
        (double W, double H)? deviceSize = null;
        if (explicitDev)
        {
            var d0 = devices![0];
            if (d0.DeviceType == (int)UInkDeviceType.Display && d0.DisplayWidth > 0 && d0.DisplayHeight > 0)
                deviceSize = (d0.DisplayWidth, d0.DisplayHeight);
            else if (d0.DeviceType == (int)UInkDeviceType.Window && d0.WindowWidth > 0 && d0.WindowHeight > 0)
                deviceSize = (d0.WindowWidth, d0.WindowHeight);
        }
        var resolved = new List<(UInkCanvasRecord Rec, UInkWorkspace Ws)>();
        foreach (var rec in doc.Canvases)
        {
            if (explicitDev && !string.Equals(rec.Canvas.DeviceGuid, firstDev, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(rec.Canvas.DeviceGuid)) result.Notes.Add("DEV-多屏回退");
                continue;
            }
            UInkWorkspace? ws = wsList.FirstOrDefault(w =>
                string.Equals(w.Guid, rec.Canvas.WorkspaceGuid, StringComparison.OrdinalIgnoreCase));
            if (ws == null)
            {
                result.Notes.Add("FILE-23");
                ws = new UInkWorkspace { Guid = rec.Canvas.WorkspaceGuid, WorkspaceType = 0 };
                wsList.Add(ws);
            }
            resolved.Add((rec, ws));
        }

        var pdfWs = wsList.FirstOrDefault(w => w.WorkspaceType == 2) ?? wsList.FirstOrDefault(w => w.WorkspaceType == 0);
        var boardWs = wsList.FirstOrDefault(w => w.WorkspaceType == 1);

        if (pdfWs != null)
        {
            bool slideIdNoted = false;
            var pdfCanvases = resolved.Where(x => ReferenceEquals(x.Ws, pdfWs)).Select(x => x.Rec).ToList();
            foreach (var pageGroup in GroupPages(pdfCanvases))
            {
                var layer0 = pageGroup.OrderBy(r => r.Canvas.LayerIndex).First();
                var cv = layer0.Canvas;
                if (cv.PageState == 1)
                {
                    result.Notes.Add("CANVAS-11");
                    continue;   // 保留页不放进正常页序
                }
                if (cv.PageKind == 1)
                {
                    result.Notes.Add("canvas-end-screen");
                    continue;
                }
                if ((cv.Binding ?? 0) == 0 && cv.SlideId.HasValue && !slideIdNoted)
                {
                    slideIdNoted = true;
                    result.Notes.Add("slideId-fallback");
                }
                int pageIndex = (int)cv.PageIndex;
                var transform = PdfPageTransform(cv, deviceSize, pageIndex, pdfPageSizes);
                var strokes = ComposePageStrokes(pageGroup, extra, includeMedia: false, result.Notes,
                    transform: transform);
                if (result.PdfPages.TryGetValue(pageIndex, out var existing))
                {
                    foreach (Stroke s in strokes) existing.Add(s);
                }
                else result.PdfPages[pageIndex] = strokes;
            }
        }

        if (boardWs != null)
        {
            var boardCanvases = resolved.Where(x => ReferenceEquals(x.Ws, boardWs)).Select(x => x.Rec).ToList();
            foreach (var pageGroup in GroupPages(boardCanvases))
            {
                var layer0 = pageGroup.OrderBy(r => r.Canvas.LayerIndex).First();
                var cv = layer0.Canvas;
                int slot = (int)cv.PageIndex + 1;
                if (slot < 1 || slot > 99)
                {
                    result.Notes.Add("board-slot-range");
                    continue;
                }
                var images = new List<UInkBoardImageData>();
                var strokes = ComposePageStrokes(pageGroup, extra, includeMedia: true, result.Notes, images,
                    UInkViewportTransform.FromViewport(cv.Viewport));
                result.BoardPages[slot] = new UInkBoardPageData { Slot = slot, Strokes = strokes, Images = images };
            }
        }
        return result;
    }

    private static List<List<UInkCanvasRecord>> GroupPages(List<UInkCanvasRecord> canvases)
    {
        var groups = new Dictionary<string, List<UInkCanvasRecord>>(StringComparer.OrdinalIgnoreCase);
        int anon = 0;
        foreach (var rec in canvases.OrderBy(r => r.StreamOrdinal))
        {
            string key = string.IsNullOrEmpty(rec.Canvas.PageGuid) ? "#anon" + anon++ : rec.Canvas.PageGuid;
            if (!groups.TryGetValue(key, out var list))
                groups[key] = list = new List<UInkCanvasRecord>();
            list.Add(rec);
        }
        return groups.Values
            .OrderBy(g => g.Min(r => r.Canvas.PageIndex))
            .ThenBy(g => g.Min(r => r.StreamOrdinal))
            .ToList();
    }

    /// <summary>PDF 页坐标映射：把文件里的源页矩形映射到目标 PDF 页内容坐标系（异构页尺寸按页归一化）。
    /// 优先用本应用写入的 page-size 私有字段；外部文件按显式 Device + viewport 推出可见画布矩形；隐式 Device 按原坐标直用。</summary>
    private static UInkViewportTransform PdfPageTransform(UInkCanvas canvas,
        (double W, double H)? deviceSize, int pageIndex,
        IReadOnlyList<(double Width, double Height)>? targets)
    {
        if (targets == null || pageIndex < 0 || pageIndex >= targets.Count) return UInkViewportTransform.FromViewport(canvas.Viewport);
        double tw = targets[pageIndex].Width, th = targets[pageIndex].Height;
        if (!(tw > 0) || !(th > 0)) return UInkViewportTransform.FromViewport(canvas.Viewport);

        // 源页矩形（文件 canvas 坐标系）
        if (canvas.Extra != null && canvas.Extra.TryGetValue(PageSizeExtraKey, out var sizeText) &&
            TryParseSize(sizeText, out double sw0, out double sh0) && sw0 > 0 && sh0 > 0)
        {
            return UInkViewportTransform.FromRectMap(0, 0, sw0, sh0, 0, 0, tw, th);
        }
        if (deviceSize.HasValue && deviceSize.Value.W > 0 && deviceSize.Value.H > 0)
        {
            var vp = canvas.Viewport;
            double scale = vp != null && double.IsFinite(vp.Scale) && vp.Scale > 0 ? vp.Scale : 1;
            double vx = vp != null && double.IsFinite(vp.X) ? vp.X : 0;
            double vy = vp != null && double.IsFinite(vp.Y) ? vp.Y : 0;
            double sw = deviceSize.Value.W / scale;
            double sh = deviceSize.Value.H / scale;
            return UInkViewportTransform.FromRectMap(vx, vy, sw, sh, 0, 0, tw, th);
        }
        // 隐式 Device（无注册表）：坐标按当前页面单位直用（viewport 恒等即原坐标）
        return UInkViewportTransform.FromViewport(canvas.Viewport);
    }

    private static bool TryParseSize(string text, out double w, out double h)
    {
        w = h = 0;
        var parts = text.Split(';');
        if (parts.Length != 2) return false;
        if (!double.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out w)) return false;
        if (!double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out h)) return false;
        return double.IsFinite(w) && double.IsFinite(h) && w > 0 && h > 0;
    }

    private static StrokeCollection ComposePageStrokes(List<UInkCanvasRecord> pageGroup,
        Dictionary<string, byte[]>? extra, bool includeMedia, List<string> notes,
        List<UInkBoardImageData>? imagesOut = null, UInkViewportTransform? transform = null)
    {
        var ordered = pageGroup.OrderBy(r => r.Canvas.LayerIndex).ThenBy(r => r.StreamOrdinal).ToList();
        var vp = transform ?? UInkViewportTransform.FromViewport(ordered[0].Canvas.Viewport);

        var blocks = new List<UInkBlock>();
        foreach (var rec in ordered) blocks.AddRange(rec.Blocks);

        // CLEAR-7 回退：只显示该 Canvas 最后一个 Clear 之后的内容
        int lastClear = blocks.FindLastIndex(b => b is UInkClear);
        if (lastClear >= 0)
        {
            notes.Add("CLEAR-7");
            blocks = blocks.GetRange(lastClear + 1, blocks.Count - lastClear - 1);
        }

        var strokes = new StrokeCollection();
        Action<string> note = n => { if (notes.Count < 256) notes.Add(n); };
        foreach (var block in blocks)
        {
            switch (block)
            {
                case UInkInk ink:
                {
                    var stroke = UInkConvert.InkToStroke(ink, vp, note);
                    if (stroke != null) strokes.Add(stroke);
                    break;
                }
                case UInkShape shape:
                {
                    var shapeStrokes = UInkConvert.ShapeToStrokes(shape, vp, note);
                    if (shapeStrokes != null)
                        foreach (Stroke s in shapeStrokes) strokes.Add(s);
                    break;
                }
                case UInkMedia media:
                {
                    if (!includeMedia)
                    {
                        note("MEDIA-pdf-skip");
                        break;
                    }
                    if (media.MimeType == null || !media.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    {
                        note("MEDIA-unsupported");
                        break;
                    }
                    string? normPath = UInkExtraArchive.NormalizeEntryPath(media.Path);
                    byte[]? bytes = null;
                    if (normPath != null && extra != null) extra.TryGetValue(normPath, out bytes);
                    if (UInkConvert.TryMediaToBoardImage(media, bytes, out var data, note) && data != null)
                        imagesOut?.Add(data);
                    break;
                }
            }
        }
        return strokes;
    }
}
