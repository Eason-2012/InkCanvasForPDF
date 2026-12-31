using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Ink;
using InkCanvasForPDF.Board.Helpers;
using InkCanvasForPDF.Services;
using InkCanvasForPDF.Services.UInk;

namespace InkCanvasForPDF.Board;

public partial class BoardView
{
    /// <summary>导入 UInk 墨迹（左侧工具栏「导入墨迹」按钮；仅导入画板页）。</summary>
    private async void BtnImportUInk_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow mw)
            await mw.ImportBoardUInkAsync();
        else
            ShowNotificationAsync("无法打开 UInk 导入");
    }

    /// <summary>导出 UInk 墨迹（左侧工具栏「导出墨迹」按钮；仅导出画板页）。</summary>
    private async void BtnExportUInk_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow mw)
            await mw.ExportBoardUInkAsync();
        else
            ShowNotificationAsync("无法打开 UInk 导出");
    }

    // ═══ UInk 画板页快照 / 应用（MainWindow_UInk 调用）═══

    internal sealed class BoardPageSnapshot
    {
        public int Slot;
        public StrokeCollection Strokes = new();
        public byte[]? ImagesJson;
    }

    /// <summary>采集全部画板槽位（1..Total）的笔迹与图片 JSON：当前活动槽位用实时画布，其余读持久化库。</summary>
    internal List<BoardPageSnapshot> CaptureBoardPages(InkStoreService? store, out int total)
    {
        int cur = CurrentWhiteboardIndex;
        total = WhiteboardTotalCount;
        if (currentMode == 1) PersistCurrentSlot();   // 当前槽位立即落库（同步序列化）
        Dictionary<int, byte[]>? slotBytes = null;
        Dictionary<int, byte[]>? imageBytes = null;
        if (store != null)
        {
            try
            {
                store.WaitPendingWrites();   // 等后台写队列排空后再读，避免读到旧槽位
                slotBytes = store.LoadBoardSlots();
                imageBytes = store.LoadBoardImages();
            }
            catch (Exception ex)
            {
                App.Log("UInk.CaptureBoard", ex);
            }
        }
        var list = new List<BoardPageSnapshot>(total);
        for (int slot = 1; slot <= total; slot++)
        {
            var snap = new BoardPageSnapshot { Slot = slot };
            if (currentMode == 1 && slot == cur)
            {
                snap.Strokes = inkCanvas.Strokes;
                snap.ImagesJson = SerializeActiveImages();
            }
            else
            {
                if (slotBytes != null && slotBytes.TryGetValue(slot, out var sb) && sb != null && sb.Length > 0)
                {
                    try { snap.Strokes = InkStoreService.Deserialize(sb); }
                    catch (Exception ex) { App.Log($"UInk.CaptureBoard slot{slot}", ex); }
                }
                if (imageBytes != null && imageBytes.TryGetValue(slot, out var ib) && ib != null)
                    snap.ImagesJson = ib;
                else
                    snap.ImagesJson = _boardImageSlots[slot];
            }
            list.Add(snap);
        }
        return list;
    }

    /// <summary>导出全部画板页为 UInk 页面数据（槽位 1..Total，含插入图片）。</summary>
    internal List<UInkBoardPageData> ExportBoardUInkPages(InkStoreService? store, out double canvasWidth, out double canvasHeight)
    {
        canvasWidth = inkCanvas.ActualWidth > 0 ? inkCanvas.ActualWidth : (Width > 0 ? Width : 800);
        canvasHeight = inkCanvas.ActualHeight > 0 ? inkCanvas.ActualHeight : (Height > 0 ? Height : 600);
        var snaps = CaptureBoardPages(store, out _);
        var pages = new List<UInkBoardPageData>(snaps.Count);
        foreach (var snap in snaps)
        {
            var page = new UInkBoardPageData { Slot = snap.Slot, Strokes = snap.Strokes };
            foreach (var rec in ParseImageRecords(snap.ImagesJson))
            {
                if (rec.Png == null || rec.Png.Length == 0) continue;
                page.Images.Add(new UInkBoardImageData
                {
                    X = rec.X,
                    Y = rec.Y,
                    Width = rec.Width,
                    Height = rec.Height,
                    Opacity = rec.Opacity,
                    Matrix = rec.Matrix is { Length: 6 } ? rec.Matrix : new double[] { 1, 0, 0, 1, 0, 0 },
                    Png = rec.Png
                });
            }
            pages.Add(page);
        }
        return pages;
    }

    /// <summary>把 UInk 解析出的画板页写回槽位（支持覆盖/追加），同步当前活动画布、撤销历史与持久化。</summary>
    internal void ApplyImportedBoardUInk(IReadOnlyDictionary<int, UInkBoardPageData> importedPages, bool append, InkStoreService? store)
    {
        if (importedPages == null || importedPages.Count == 0) return;

        int newTotal = WhiteboardTotalCount;
        Dictionary<int, BoardPageSnapshot>? existing = null;
        if (append)
        {
            existing = new Dictionary<int, BoardPageSnapshot>();
            foreach (var snap in CaptureBoardPages(store, out _)) existing[snap.Slot] = snap;
        }

        var replacements = new Dictionary<int, (StrokeCollection Strokes, byte[]? ImagesJson)>();
        foreach (var kv in importedPages.OrderBy(k => k.Key))
        {
            int slot = kv.Key;
            if (slot < 1 || slot > 99) continue;
            var page = kv.Value;
            var strokes = new StrokeCollection();
            var images = new List<BoardImageRecord>();
            if (append && existing != null && existing.TryGetValue(slot, out var old))
            {
                foreach (Stroke s in old.Strokes) strokes.Add(s.Clone());
                images.AddRange(ParseImageRecords(old.ImagesJson));
            }
            foreach (Stroke s in page.Strokes) strokes.Add(s.Clone());
            foreach (var img in page.Images)
            {
                images.Add(new BoardImageRecord
                {
                    X = img.X,
                    Y = img.Y,
                    Width = img.Width,
                    Height = img.Height,
                    Opacity = img.Opacity,
                    Matrix = img.Matrix is { Length: 6 } ? img.Matrix : new double[] { 1, 0, 0, 1, 0, 0 },
                    Png = img.Png
                });
            }
            byte[]? json = SerializeImageRecords(images);
            replacements[slot] = (strokes, json);
            if (slot > newTotal) newTotal = slot;
        }
        if (replacements.Count == 0) return;

        foreach (var kv in replacements)
        {
            int slot = kv.Key;
            var strokes = kv.Value.Strokes;
            var json = kv.Value.ImagesJson;
            TimeMachineHistories[slot] = new[] { new TimeMachineHistory(strokes, TimeMachineHistoryType.UserInput, false) };
            _boardImageSlots[slot] = json;
            PersistSink?.Invoke(slot, strokes);
            PersistImagesSink?.Invoke(slot, json);
        }
        WhiteboardTotalCount = Math.Clamp(Math.Max(WhiteboardTotalCount, newTotal), 1, 99);
        CurrentWhiteboardIndex = Math.Clamp(CurrentWhiteboardIndex, 1, WhiteboardTotalCount);

        if (currentMode == 1 && replacements.ContainsKey(CurrentWhiteboardIndex))
        {
            ClearStrokes(true);
            RemoveImageChildren();
            RestoreStrokes();
            AttachSlotImages();
        }
        UpdateIndexInfoDisplay();
        InkChanged?.Invoke();
    }
}
