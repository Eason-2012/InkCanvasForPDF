#nullable disable warnings

using InkCanvasForPDF.Board.Helpers;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace InkCanvasForPDF.Board
{
    /// <summary>画板插入媒体（图片）：插入、选择、按槽位序列化与持久化。
    /// 图片放在 inkCanvas.Children 中——InkCanvas 橡皮只作用于 Strokes，图片天然不会被擦除；
    /// 选择模式下由 InkCanvas 内建选择/拖动逻辑接管，选择工具栏的删除按钮负责删除。</summary>
    public partial class BoardView
    {
        /// <summary>每槽位图片序列化数据（1..99；null/空 = 无图片）。</summary>
        private readonly byte[]?[] _boardImageSlots = new byte[101][];
        /// <summary>当前画布图片自上次序列化后是否有变化（增删/移动/旋转/缩放/克隆）。</summary>
        private bool _boardImagesDirty;

        /// <summary>图片持久化出口（MainWindow 注入）：(槽位, 序列化字节；空=删除该槽位图片)。</summary>
        public Action<int, byte[]?>? PersistImagesSink;

        // ═══ 插入 ═══

        private void BtnInsertMedia_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "插入媒体",
                Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.svg",
                Multiselect = false
            };
            if (dlg.ShowDialog() != true) return;

            BitmapSource source;
            try
            {
                if (string.Equals(Path.GetExtension(dlg.FileName), ".svg", StringComparison.OrdinalIgnoreCase))
                {
                    // EXTRA-9 安全静态 SVG 渲染（禁脚本/外链），与 UInk 图片 Media 导入同源
                    source = InkCanvasForPDF.Services.SvgRenderer.Render(File.ReadAllBytes(dlg.FileName), 0, 0)
                        ?? throw new InvalidOperationException("SVG 渲染失败");
                }
                else
                {
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.UriSource = new Uri(dlg.FileName);
                    bitmap.EndInit();
                    bitmap.Freeze();
                    source = bitmap;
                }
            }
            catch (Exception ex)
            {
                App.Log("插入媒体", ex);
                if (Window.GetWindow(this) is MainWindow mw)
                    mw.ShowFloatingTip("图片打开失败，请换一张图片");
                return;
            }

            InsertImage(source);
        }

        private void InsertImage(BitmapSource source)
        {
            double pixelWidth = source.PixelWidth;
            double pixelHeight = source.PixelHeight;
            if (pixelWidth <= 0 || pixelHeight <= 0) return;

            double canvasWidth = inkCanvas.ActualWidth > 0 ? inkCanvas.ActualWidth : Width;
            double canvasHeight = inkCanvas.ActualHeight > 0 ? inkCanvas.ActualHeight : Height;
            if (double.IsNaN(canvasWidth) || canvasWidth <= 0) canvasWidth = 800;
            if (double.IsNaN(canvasHeight) || canvasHeight <= 0) canvasHeight = 600;

            double scale = Math.Min(1.0, Math.Min(canvasWidth * 0.5 / pixelWidth, canvasHeight * 0.5 / pixelHeight));
            double width = pixelWidth * scale;
            double height = pixelHeight * scale;

            var image = new Image
            {
                Source = source,
                Width = width,
                Height = height,
                Stretch = Stretch.Fill,
                Opacity = 1
            };
            InkCanvas.SetLeft(image, Math.Max(0, (canvasWidth - width) / 2));
            InkCanvas.SetTop(image, Math.Max(0, (canvasHeight - height) / 2));
            inkCanvas.Children.Add(image);
            timeMachine.CommitImageInsertHistory(image);   // 插入图片入撤销栈（撤销移除、重做加回）
            MarkBoardImagesDirty();
            BeginTempSelectForInsertedImage(image);
        }

        // ═══ 插入媒体后的临时选择态 ═══

        /// <summary>true = 当前选择模式由“插入媒体”临时建立；用户点空白取消选中时自动还原插入前工具。</summary>
        private bool _mediaInsertTempSelect;
        /// <summary>插入前的 InkCanvas 编辑模式（Select/Ink/EraseByPoint/EraseByStroke/None）。</summary>
        private InkCanvasEditingMode _mediaInsertPrevEditingMode;
        /// <summary>插入前的图形模式（0=非图形）。</summary>
        private int _mediaInsertPrevShapeMode;

        /// <summary>插入媒体后：记录插入前工具，临时切到选择并只选中新图片。</summary>
        private void BeginTempSelectForInsertedImage(Image image)
        {
            _mediaInsertPrevEditingMode = inkCanvas.EditingMode;
            _mediaInsertPrevShapeMode = drawingShapeMode;

            forceEraser = true;
            drawingShapeMode = 0;
            inkCanvas.IsManipulationEnabled = false;
            inkCanvas.EditingMode = InkCanvasEditingMode.Select;
            inkCanvas.Select(new StrokeCollection(), new List<UIElement> { image });
            HideSubPanels("select");
            _mediaInsertTempSelect = true;   // 必须在程序化 Select 之后置位，避免 SelectionChanged 误判为“用户手动选中”
        }

        /// <summary>临时选择态下取消选中：还原插入前的工具模式。</summary>
        private void RestoreToolAfterMediaInsert()
        {
            if (!_mediaInsertTempSelect) return;
            _mediaInsertTempSelect = false;
            if (currentMode != 1) return;                       // 已退出画板：不恢复
            if (_mediaInsertPrevEditingMode == InkCanvasEditingMode.Select) return;   // 插入前本就是选择模式

            if (_mediaInsertPrevShapeMode != 0)
            {
                SelectShape(_mediaInsertPrevShapeMode, false);  // 图形工具：恢复形状模式与高亮
                return;
            }
            if (_mediaInsertPrevEditingMode is InkCanvasEditingMode.EraseByPoint or InkCanvasEditingMode.EraseByStroke)
            {
                ApplyBoardEraserMode();                         // 橡皮工具：恢复面积擦/墨迹擦与橡皮光标
                HideSubPanels("eraser");
                return;
            }
            // 其余（画笔/颜色菜单/无工具）：恢复画笔
            forceEraser = false;
            drawingShapeMode = 0;
            inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            isLongPressSelected = false;
            HideSubPanels("pen", true);
        }

        // ═══ 选择状态标记（持久化去抖用） ═══

        private void MarkBoardImagesDirty()
        {
            _boardImagesDirty = true;
            InkChanged?.Invoke();
        }

        // ═══ 序列化 / 反序列化 ═══

        internal sealed class BoardImageRecord
        {
            public double X { get; set; }
            public double Y { get; set; }
            public double Width { get; set; }
            public double Height { get; set; }
            public double Opacity { get; set; } = 1;
            public double[] Matrix { get; set; } = Array.Empty<double>();
            public byte[] Png { get; set; } = Array.Empty<byte>();
        }

        /// <summary>读图片记录 JSON（UInk 导出/导入合并用）；空或损坏返回空列表。</summary>
        internal static List<BoardImageRecord> ParseImageRecords(byte[]? data)
        {
            if (data == null || data.Length == 0) return new List<BoardImageRecord>();
            try
            {
                return JsonSerializer.Deserialize<List<BoardImageRecord>>(data) ?? new List<BoardImageRecord>();
            }
            catch (Exception ex)
            {
                App.Log("画板图片反序列化", ex);
                return new List<BoardImageRecord>();
            }
        }

        /// <summary>图片记录列表 → JSON 字节（空列表返回 null = 删除该槽位图片行）。</summary>
        internal static byte[]? SerializeImageRecords(List<BoardImageRecord> records)
        {
            if (records == null || records.Count == 0) return null;
            try
            {
                return JsonSerializer.SerializeToUtf8Bytes(records);
            }
            catch (Exception ex)
            {
                App.Log("画板图片序列化", ex);
                return null;
            }
        }

        /// <summary>把当前画布上的图片按添加顺序序列化；无图片返回 null。</summary>
        private byte[]? SerializeActiveImages()
        {
            var records = new List<BoardImageRecord>();
            foreach (UIElement element in inkCanvas.Children)
            {
                if (element is not Image image || image.Source is not BitmapSource source)
                    continue;

                byte[] png;
                try
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(source));
                    using var ms = new MemoryStream();
                    encoder.Save(ms);
                    png = ms.ToArray();
                }
                catch (Exception ex)
                {
                    App.Log("画板图片序列化", ex);
                    continue;
                }

                double left = InkCanvas.GetLeft(image);
                double top = InkCanvas.GetTop(image);
                double width = image.Width;
                double height = image.Height;
                if (double.IsNaN(width) || width <= 0) width = image.ActualWidth;
                if (double.IsNaN(height) || height <= 0) height = image.ActualHeight;

                Matrix matrix = image.RenderTransform is { } transform ? transform.Value : Matrix.Identity;
                records.Add(new BoardImageRecord
                {
                    X = double.IsNaN(left) ? 0 : left,
                    Y = double.IsNaN(top) ? 0 : top,
                    Width = width,
                    Height = height,
                    Opacity = image.Opacity,
                    Matrix = new[] { matrix.M11, matrix.M12, matrix.M21, matrix.M22, matrix.OffsetX, matrix.OffsetY },
                    Png = png
                });
            }

            if (records.Count == 0) return null;
            try
            {
                return JsonSerializer.SerializeToUtf8Bytes(records);
            }
            catch (Exception ex)
            {
                App.Log("画板图片序列化", ex);
                return null;
            }
        }

        private static List<Image> DeserializeImages(byte[] data)
        {
            var images = new List<Image>();
            if (data == null || data.Length == 0) return images;

            List<BoardImageRecord> records;
            try
            {
                records = JsonSerializer.Deserialize<List<BoardImageRecord>>(data);
            }
            catch (Exception ex)
            {
                App.Log("画板图片反序列化", ex);
                return images;
            }
            if (records == null) return images;

            foreach (var record in records)
            {
                if (record.Png == null || record.Png.Length == 0) continue;
                try
                {
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.StreamSource = new MemoryStream(record.Png);
                    bitmap.EndInit();
                    bitmap.Freeze();

                    var image = new Image
                    {
                        Source = bitmap,
                        Width = record.Width,
                        Height = record.Height,
                        Stretch = Stretch.Fill,
                        Opacity = record.Opacity
                    };
                    InkCanvas.SetLeft(image, record.X);
                    InkCanvas.SetTop(image, record.Y);
                    if (record.Matrix is { Length: 6 })
                    {
                        var matrix = new Matrix(record.Matrix[0], record.Matrix[1], record.Matrix[2],
                            record.Matrix[3], record.Matrix[4], record.Matrix[5]);
                        if (!matrix.IsIdentity)
                            image.RenderTransform = new MatrixTransform(matrix);
                    }
                    images.Add(image);
                }
                catch (Exception ex)
                {
                    App.Log("画板图片反序列化", ex);
                }
            }
            return images;
        }

        // ═══ 槽位挂载 / 卸载 / 缓存 ═══

        /// <summary>克隆图片元素但不加入画布（供跨页复制：切页后再加入目标页）。</summary>
        private static Image CloneImageForTransfer(Image original)
        {
            var clone = new Image
            {
                Source = original.Source,
                Width = original.Width,
                Height = original.Height,
                Stretch = original.Stretch,
                Opacity = original.Opacity,
                RenderTransform = original.RenderTransform?.Clone()
            };
            InkCanvas.SetLeft(clone, InkCanvas.GetLeft(original));
            InkCanvas.SetTop(clone, InkCanvas.GetTop(original));
            return clone;
        }

        /// <summary>把当前槽位缓存的图片挂回画布（进入画板、切页后调用）。</summary>
        private void AttachSlotImages()
        {
            byte[]? data = _boardImageSlots[CurrentWhiteboardIndex];
            if (data == null || data.Length == 0) return;
            foreach (var image in DeserializeImages(data))
                inkCanvas.Children.Add(image);
        }

        /// <summary>把当前画布图片序列化进当前槽位缓存，并从画布移除（切页、退出画板前调用）。</summary>
        private void DetachCurrentImages()
        {
            _boardImageSlots[CurrentWhiteboardIndex] = SerializeActiveImages();
            RemoveImageChildren();
        }

        /// <summary>只移除画布上的图片子元素（换文档兜底）。</summary>
        private void RemoveImageChildren()
        {
            for (int i = inkCanvas.Children.Count - 1; i >= 0; i--)
            {
                if (inkCanvas.Children[i] is Image)
                    inkCanvas.Children.RemoveAt(i);
            }
        }

        /// <summary>只清临时预览层（湿墨/视觉画布），保留插入的图片。替换多指模式下的 Children.Clear()。</summary>
        private void ClearTransientInkVisuals()
        {
            for (int i = inkCanvas.Children.Count - 1; i >= 0; i--)
            {
                if (inkCanvas.Children[i] is not Image)
                    inkCanvas.Children.RemoveAt(i);
            }
        }

        /// <summary>把当前槽位图片数据写入墨迹库（仅在有变化时）。</summary>
        private void PersistBoardImages(int slot)
        {
            if (!_boardImagesDirty) return;
            _boardImagesDirty = false;
            PersistImagesSink?.Invoke(slot, SerializeActiveImages());
        }
    }
}
