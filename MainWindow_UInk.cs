using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Ink;
using iNKORE.UI.WPF.Modern.Controls;
using InkCanvasForPDF.Models;
using InkCanvasForPDF.Services.UInk;
using Microsoft.Win32;

namespace InkCanvasForPDF;

/// <summary>UInk 1.1 墨迹导入/导出入口（PDF 端文件菜单 + 画板端工具栏按钮共用）。
/// PDF 端：含 PDF 批注页（Presentation 场景 + viewport）与画板页；画板端：仅画板页。</summary>
public partial class MainWindow
{
    private enum UInkImportMode { Overwrite, Append }

    private string UInkBaseName => string.IsNullOrWhiteSpace(_viewModel.PdfName) ? "墨迹" : _viewModel.PdfName;

    /// <summary>导入 UInk 墨迹（文件 → 导入/导出 → 导入墨迹；含 PDF 页 + 画板页）。</summary>
    private async void ImportUInk_Click(object sender, RoutedEventArgs e) => await ImportUInkAsync(fromBoardSide: false);

    /// <summary>导出 UInk 墨迹（文件 → 导入/导出 → 导出墨迹；含 PDF 页 + 画板页）。</summary>
    private async void ExportUInk_Click(object sender, RoutedEventArgs e) => await ExportUInkAsync(fromBoardSide: false);

    internal async Task ImportBoardUInkAsync() => await ImportUInkAsync(fromBoardSide: true);

    internal async Task ExportBoardUInkAsync() => await ExportUInkAsync(fromBoardSide: true);

    private async Task ExportUInkAsync(bool fromBoardSide)
    {
        try
        {
            if (!_viewModel.HasPdf || _viewModel.Pages.Count == 0) return;
            var dlg = new SaveFileDialog
            {
                Title = fromBoardSide ? "导出画板墨迹" : "导出墨迹",
                Filter = "UInk 墨迹文件|*.uink",
                DefaultExt = ".uink",
                FileName = UInkBaseName + (fromBoardSide ? "_board.uink" : ".uink"),
                OverwritePrompt = true
            };
            if (dlg.ShowDialog(this) != true) return;

            var boardPages = Board.ExportBoardUInkPages(_viewModel.InkStore, out double bw, out double bh);
            UInkExportResult export;
            int pdfPageCount = 0;
            if (fromBoardSide)
            {
                export = UInkTransfer.BuildDocument(null, boardPages, bw, bh, _viewModel.PdfName);
            }
            else
            {
                var pdfPages = new List<UInkPdfPageData>(_viewModel.Pages.Count);
                foreach (var page in _viewModel.Pages)
                {
                    var pageImages = new List<UInkBoardImageData>();
                    foreach (var img in page.Images)
                    {
                        if (img.Png == null || img.Png.Length == 0) continue;
                        pageImages.Add(new UInkBoardImageData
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
                    pdfPages.Add(new UInkPdfPageData
                    {
                        PageIndex = page.PageIndex,
                        Width = page.ContentWidth,
                        Height = page.ContentHeight,
                        Strokes = page.Strokes,
                        Images = pageImages
                    });
                }
                pdfPageCount = pdfPages.Count;
                bool boardHasContent = boardPages.Any(p => p.Strokes.Count > 0 || p.Images.Count > 0);
                export = UInkTransfer.BuildDocument(pdfPages, boardHasContent ? boardPages : null, bw, bh, _viewModel.PdfName);
            }

            UInkWriter.Save(export.Document, dlg.FileName, export.Media);

            string msg;
            if (fromBoardSide)
            {
                msg = $"已导出画板墨迹：{boardPages.Count} 页";
            }
            else
            {
                int boardPageCount = Math.Max(0, (int)export.Document.Header.PageNum - pdfPageCount);
                msg = $"已导出墨迹：PDF {pdfPageCount} 页" + (boardPageCount > 0 ? $"，画板 {boardPageCount} 页" : "");
            }
            if (export.Media.Count > 0) msg += $"，图片 {export.Media.Count} 张";
            ShowFloatingTip(msg, InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            App.Log("UInk.Export", ex);
            ShowFloatingTip("导出墨迹失败，请查看错误日志", InfoBarSeverity.Error);
        }
        await Task.CompletedTask;
    }

    private async Task ImportUInkAsync(bool fromBoardSide)
    {
        try
        {
            if (!_viewModel.HasPdf || _viewModel.Pages.Count == 0) return;
            var dlg = new OpenFileDialog
            {
                Title = fromBoardSide ? "导入画板墨迹" : "导入墨迹",
                Filter = "UInk 墨迹文件|*.uink",
                Multiselect = false
            };
            if (dlg.ShowDialog(this) != true) return;

            var pageSizes = _viewModel.Pages
                .Select(p => (Width: (double)p.ContentWidth, Height: (double)p.ContentHeight))
                .ToList();
            var imported = UInkTransfer.ImportFile(dlg.FileName, out string? error, pageSizes);
            if (imported == null)
            {
                ShowFloatingTip(error ?? "无法读取该 UInk 文件", InfoBarSeverity.Error);
                return;
            }
            if (fromBoardSide)
            {
                imported.PdfPages.Clear();   // 画板端导入仅包含画板页
                imported.PdfImages.Clear();
                if (imported.BoardPages.Count == 0)
                {
                    ShowFloatingTip("该文件中没有画板墨迹页", InfoBarSeverity.Warning);
                    return;
                }
            }
            else if (imported.PdfPages.Count == 0 && imported.PdfImages.Count == 0 && imported.BoardPages.Count == 0)
            {
                ShowFloatingTip("该文件中没有可导入的墨迹页", InfoBarSeverity.Warning);
                return;
            }

            var pdfTargets = new Dictionary<int, StrokeCollection>();
            if (!fromBoardSide)
            {
                foreach (var kv in imported.PdfPages)
                {
                    if (kv.Key < 0 || kv.Key >= _viewModel.Pages.Count) continue;
                    pdfTargets[kv.Key] = kv.Value;
                }
            }

            string desc = BuildImportDescription(pdfTargets.Count, imported.BoardPages.Count, imported, fromBoardSide);
            var mode = await AskUInkImportModeAsync(desc);
            if (mode == null) return;

            // PDF 页：不设 CodeInput 门，走现有 StrokesChanged 簿记（自动持久化/缩略图/撤销历史）
            foreach (var kv in pdfTargets.OrderBy(x => x.Key))
            {
                var page = _viewModel.Pages[kv.Key];
                if (mode == UInkImportMode.Overwrite) page.Strokes.Clear();
                if (kv.Value.Count > 0) page.Strokes.Add(kv.Value);
            }

            // PDF 页图片（UInk Media 导入）：覆盖模式替换该页图片，追加模式追加；写持久化并刷新已挂载画布
            if (mode == UInkImportMode.Overwrite)
            {
                foreach (var pageIndex in pdfTargets.Keys)
                {
                    if (imported.PdfImages.ContainsKey(pageIndex)) continue;
                    var page = _viewModel.Pages[pageIndex];
                    if (page.Images.Count == 0) continue;
                    page.Images.Clear();
                    PersistPageImages(pageIndex, page);
                    RefreshPageImages(pageIndex);
                }
            }
            foreach (var kv in imported.PdfImages.OrderBy(x => x.Key))
            {
                if (kv.Key < 0 || kv.Key >= _viewModel.Pages.Count) continue;
                var page = _viewModel.Pages[kv.Key];
                if (mode == UInkImportMode.Overwrite) page.Images.Clear();
                foreach (var img in kv.Value)
                {
                    if (img.Png == null || img.Png.Length == 0) continue;
                    page.Images.Add(new PageImageRecord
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
                PersistPageImages(kv.Key, page);
                RefreshPageImages(kv.Key);
            }
            if (imported.BoardPages.Count > 0)
                Board.ApplyImportedBoardUInk(imported.BoardPages, mode == UInkImportMode.Append, _viewModel.InkStore);

            string msg;
            if (fromBoardSide)
            {
                msg = $"已导入画板墨迹：{imported.BoardPages.Count} 页";
            }
            else
            {
                msg = $"已导入墨迹：PDF {pdfTargets.Count} 页";
                if (imported.BoardPages.Count > 0) msg += $"，画板 {imported.BoardPages.Count} 页";
            }
            if (imported.TruncatedOrCorrupted) msg += "（文件尾部不完整，已读取完整部分）";
            msg += imported.NotesSummary();
            ShowFloatingTip(msg, InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            App.Log("UInk.Import", ex);
            ShowFloatingTip("导入墨迹失败，请查看错误日志", InfoBarSeverity.Error);
        }
    }

    private void PersistPageImages(int pageIndex, PageModel page)
    {
        var store = _viewModel.InkStore;
        if (store == null) return;
        byte[]? json = page.Images.Count == 0
            ? null
            : System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(page.Images);
        store.SavePdfImages(pageIndex, json);
    }

    private void RefreshPageImages(int pageIndex)
    {
        foreach (var canvas in _pageInkCanvases)
            if (canvas.DataContext is PageModel pm && pm.PageIndex == pageIndex)
                AttachPageImages(canvas, pm);
    }

    private static string BuildImportDescription(int pdfPageCount, int boardPageCount, UInkImportResult imported, bool fromBoardSide)
    {
        var parts = new List<string>();
        if (!fromBoardSide && pdfPageCount > 0) parts.Add($"PDF {pdfPageCount} 页");
        if (boardPageCount > 0)
        {
            int imgCount = imported.BoardPages.Values.Sum(p => p.Images.Count);
            parts.Add($"画板 {boardPageCount} 页" + (imgCount > 0 ? $"（含 {imgCount} 张图片）" : ""));
        }
        string target = parts.Count > 0 ? string.Join("、", parts) : "无";
        return $"将导入：{target}。\n请选择导入方式：「覆盖」会清空对应页原有墨迹后替换；「追加」会保留原有内容并叠加。";
    }

    private async Task<UInkImportMode?> AskUInkImportModeAsync(string description)
    {
        var dialog = new ContentDialog
        {
            Title = "导入墨迹",
            Content = description,
            PrimaryButtonText = "覆盖",
            SecondaryButtonText = "追加",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Owner = this
        };
        var res = await dialog.ShowAsync();
        if (res == ContentDialogResult.Primary) return UInkImportMode.Overwrite;
        if (res == ContentDialogResult.Secondary) return UInkImportMode.Append;
        return null;
    }
}
