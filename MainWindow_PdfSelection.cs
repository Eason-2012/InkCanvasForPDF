#nullable disable warnings

using InkCanvasForPDF.Board.Helpers;
using InkCanvasForPDF.ViewModels;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Point = System.Windows.Point;

namespace InkCanvasForPDF;

/// <summary>PDF 批注"选择"（ICA 屏幕批注 MW_SelectionGestures.cs 移植）：套索选中笔画后弹出选择浮动工具栏，
/// 支持鼠标拖移、双指旋转/缩放/平移、克隆模式、衍至画板、粗细、翻转、旋转、改色、存为图片、删除。
/// 适配点：ICA 单画布全窗 → PDF 多页画布。inkCanvas 等价物是 <see cref="_selectionInkCanvas"/>（最近触发
/// SelectionChanged 的页面画布）；选择遮罩逐页放置（必须与页面画布同坐标系），浮动工具栏为窗口级单实例
/// （页面处于整层 DisplayScale 缩放层内，页内放置会随缩放变形），定位经 TransformToVisual 换算窗口坐标。</summary>
public partial class MainWindow
{
    // ═══ 选择状态（ICA MW_SelectionGestures.cs 同名字段等价；inkCanvas → _selectionInkCanvas）═══

    private InkCanvas? _selectionInkCanvas;   // 最近有选区的页面画布（ICA inkCanvas 等价）

    bool isStrokeSelectionCloneOn;

    private void BorderStrokeSelectionClone_Click(object sender, RoutedEventArgs e)
    {
        if (isStrokeSelectionCloneOn)
        {
            IconStrokeSelectionClone.SetResourceReference(TextBlock.ForegroundProperty, "FloatBarForeground");
            isStrokeSelectionCloneOn = false;
        }
        else
        {
            IconStrokeSelectionClone.SetResourceReference(TextBlock.ForegroundProperty, "FloatBarBackground");
            isStrokeSelectionCloneOn = true;
        }
        if (_selectionInkCanvas != null) updateBorderStrokeSelectionControlLocation();   // 克隆模式切换 → 手柄显隐跟随
    }

    private void BorderStrokeSelectionCloneToBoardOrNewPage_Click(object sender, RoutedEventArgs e)
    {
        // ICA 屏幕批注（currentMode == 0）分支：衍至画板 = 克隆选中笔画 → 进入画板 → 粘贴（PDF 恒走此分支）
        if (_selectionInkCanvas == null)
            return;
        var strokes = _selectionInkCanvas.GetSelectedStrokes();
        _selectionInkCanvas.Select(new StrokeCollection());
        strokes = strokes.Clone();
        SetBoardMode(true);
        Board.inkCanvas.Strokes.Add(strokes);
    }

    private void GridPenWidthDecrease_Click(object sender, RoutedEventArgs e)
    {
        ChangeSelectedStrokeThickness(0.8);
    }

    private void GridPenWidthIncrease_Click(object sender, RoutedEventArgs e)
    {
        ChangeSelectedStrokeThickness(1.25);
    }

    private void GridPenWidthRestore_Click(object sender, RoutedEventArgs e)
    {
        if (_selectionInkCanvas == null) return;
        foreach (Stroke stroke in _selectionInkCanvas.GetSelectedStrokes())
        {
            stroke.DrawingAttributes.Width = _selectionInkCanvas.DefaultDrawingAttributes.Width;
            stroke.DrawingAttributes.Height = _selectionInkCanvas.DefaultDrawingAttributes.Height;
        }
        CommitDrawingAttributesHistoryIfAny();   // 属性改完立即入撤销（粗细 +/- 同款）
    }

    private void BorderStrokeSelectionDelete_Click(object sender, RoutedEventArgs e)
    {
        // ICA SymbolIconDelete_MouseUp 选中分支（选择工具栏仅在有选区时可见，无整页清空语义）
        if (_selectionInkCanvas == null) return;
        if (_selectionInkCanvas.GetSelectedStrokes().Count > 0)
        {
            _selectionInkCanvas.Strokes.Remove(_selectionInkCanvas.GetSelectedStrokes());
            HidePageSelectionCover(_selectionInkCanvas);
            BorderStrokeSelectionControl.Visibility = Visibility.Collapsed;
        }
    }

    private void BtnStrokeSelectionSaveToImage_Click(object sender, RoutedEventArgs e)
    {
        if (_selectionInkCanvas == null) return;
        StrokeCollection selectedStrokes = _selectionInkCanvas.GetSelectedStrokes();
        if (selectedStrokes.Count == 0) return;

        // 始终带选区背景：选区下方的 PDF 内容 + 选中墨迹；位图/尺寸不可用时回退为纯墨迹（透明背景）
        BitmapSource output = _selectionInkCanvas.DataContext is Models.PageModel page
                              && page.Image is BitmapSource pageBitmap
                              && page.Width > 0 && page.Height > 0
                              && page.ContentWidth > 0 && page.ContentHeight > 0
            ? RenderSelectionOnPageBackground(pageBitmap, selectedStrokes, page)
            : RenderSelectionInkOnly(selectedStrokes);

        SaveFileDialog saveFileDialog = new SaveFileDialog();
        saveFileDialog.Filter = "PNG Images|*.png";
        saveFileDialog.Title = "Save Selected Ink as PNG";
        saveFileDialog.FileName = DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss-fff");

        if (saveFileDialog.ShowDialog() == true)
        {
            PngBitmapEncoder encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(output));

            using (FileStream fileStream = new FileStream(saveFileDialog.FileName, FileMode.Create))
            {
                encoder.Save(fileStream);
            }
        }
    }

    /// <summary>纯墨迹导出（无 PDF 背景可用时的回退）：选中笔画包围盒 + 10 DIP 留白，透明背景。</summary>
    private static BitmapSource RenderSelectionInkOnly(StrokeCollection selectedStrokes)
    {
        Rect bounds = selectedStrokes.GetBounds();
        double width = bounds.Width + 10;
        double height = bounds.Height + 10;
        RenderTargetBitmap renderTarget = new RenderTargetBitmap(
            (int)Math.Ceiling(width), (int)Math.Ceiling(height),
            96, 96, PixelFormats.Pbgra32);

        DrawingVisual drawingVisual = new DrawingVisual();
        using (DrawingContext drawingContext = drawingVisual.RenderOpen())
        {
            drawingContext.PushTransform(new TranslateTransform(-bounds.X, -bounds.Y));
            foreach (Stroke stroke in selectedStrokes)
            {
                stroke.Draw(drawingContext);
            }
        }

        renderTarget.Render(drawingVisual);
        renderTarget.Freeze();
        return renderTarget;
    }

    /// <summary>选区 + PDF 背景导出：整页复合（PrintService 同款，墨迹按内容 DIP→像素缩放 + 按页旋转）后按选区裁剪。
    /// 包围盒是未旋转内容坐标；位图像素 = 显示槽位 DIP × 渲染倍率，倍率 r = bmp.PixelWidth / page.Width。</summary>
    private static BitmapSource RenderSelectionOnPageBackground(
        BitmapSource pageBitmap, StrokeCollection strokes, Models.PageModel page)
    {
        const double padding = 10;
        Rect b = strokes.GetBounds();
        double x0 = Math.Max(0, b.X - padding), y0 = Math.Max(0, b.Y - padding);
        double x1 = Math.Min(page.ContentWidth, b.Right + padding), y1 = Math.Min(page.ContentHeight, b.Bottom + padding);
        if (x1 <= x0 || y1 <= y0)
        {
            x0 = b.X; y0 = b.Y; x1 = b.Right; y1 = b.Bottom;
        }
        if (x1 <= x0 || y1 <= y0)
            return RenderSelectionInkOnly(strokes);

        BitmapSource full = Services.PrintService.CompositePageWithInk(pageBitmap, new List<Stroke>(strokes),
            page.ContentWidth, page.ContentHeight, page.ContentWidth, page.ContentHeight, page.Rotation);

        double r = pageBitmap.PixelWidth / (double)Math.Max(1, page.Width);   // 两轴同倍率（烘焙 DPI 保证）
        int Wp = full.PixelWidth, Hp = full.PixelHeight;
        int cx, cy, cw, ch;
        switch (page.Rotation)
        {
            case 90:   // 顺时针：内容 (x,y) → (UH-y, x)
                cx = Px(Wp - y1 * r); cy = Px(x0 * r);
                cw = Px((y1 - y0) * r); ch = Px((x1 - x0) * r);
                break;
            case 180:  // (x,y) → (UW-x, UH-y)
                cx = Px(Wp - x1 * r); cy = Px(Hp - y1 * r);
                cw = Px((x1 - x0) * r); ch = Px((y1 - y0) * r);
                break;
            case 270:  // (x,y) → (y, UW-x)
                cx = Px(y0 * r); cy = Px(Hp - x1 * r);
                cw = Px((y1 - y0) * r); ch = Px((x1 - x0) * r);
                break;
            default:
                cx = Px(x0 * r); cy = Px(y0 * r);
                cw = Px((x1 - x0) * r); ch = Px((y1 - y0) * r);
                break;
        }
        cx = Math.Clamp(cx, 0, Math.Max(0, Wp - 1));
        cy = Math.Clamp(cy, 0, Math.Max(0, Hp - 1));
        cw = Math.Clamp(cw, 1, Wp - cx);
        ch = Math.Clamp(ch, 1, Hp - cy);

        var crop = new CroppedBitmap(full, new Int32Rect(cx, cy, cw, ch));
        crop.Freeze();
        return crop;

        static int Px(double v) => (int)Math.Round(v);
    }

    private void ChangeSelectedStrokeThickness(double multipler)
    {
        if (_selectionInkCanvas == null) return;
        foreach (Stroke stroke in _selectionInkCanvas.GetSelectedStrokes())
        {
            var newWidth = stroke.DrawingAttributes.Width * multipler;
            var newHeight = stroke.DrawingAttributes.Height * multipler;
            if (newWidth >= DrawingAttributes.MinWidth && newWidth <= DrawingAttributes.MaxWidth
                && newHeight >= DrawingAttributes.MinHeight && newHeight <= DrawingAttributes.MaxHeight)
            {
                stroke.DrawingAttributes.Width = newWidth;
                stroke.DrawingAttributes.Height = newHeight;
            }
        }
        CommitDrawingAttributesHistoryIfAny();
    }

    private void MatrixTransform(int type)
    {
        if (_selectionInkCanvas == null) return;
        Matrix m = new Matrix();
        Point center = new Point(_selectionInkCanvas.GetSelectionBounds().Left + _selectionInkCanvas.GetSelectionBounds().Width / 2,
            _selectionInkCanvas.GetSelectionBounds().Top + _selectionInkCanvas.GetSelectionBounds().Height / 2);

        switch (type)
        {
            case 1: // Flip Horizontal
                m.ScaleAt(-1, 1, center.X, center.Y);
                break;
            case 2: // Flip Vertical
                m.ScaleAt(1, -1, center.X, center.Y);
                break;
            default: // Rotate
                m.RotateAt(type, center.X, center.Y);
                break;
        }

        BeginSelectionTransformGesture();
        StrokeCollection targetStrokes = _selectionInkCanvas.GetSelectedStrokes();
        foreach (Stroke stroke in targetStrokes)
        {
            stroke.Transform(m, false);
        }

        List<Image> selectedImages = InkCanvasImageHelper.GetSelectedImages(_selectionInkCanvas);
        foreach (Image image in selectedImages)
        {
            ApplyImageMatrixTransform(image, m, center);
        }
        EndSelectionTransformGesture();   // 一次旋转/翻转 = 一条撤销（点集 + 粗细 + 图片）

        updateBorderStrokeSelectionControlLocation();   // 旋转/翻转后选区边界变化 → 手柄与工具栏跟随
    }

    private void ApplyImageMatrixTransform(Image image, Matrix matrix, Point center, double transX = 0, double transY = 0)
    {
        RecordImageSnapshotBeforeMutation(image);   // 手势内首次改图前记录初始快照（克隆图片自动跳过）
        // handle Translate:
        InkCanvas.SetLeft(image, InkCanvas.GetLeft(image) + transX);
        InkCanvas.SetTop(image, InkCanvas.GetTop(image) + transY);
        // handle Rotate and Scale:
        TransformGroup transformGroup = InkCanvasImageHelper.GetOrCreateTransformGroup(image);
        TransformGroup centeredTransformGroup = new TransformGroup();
        // move to the center point
        double dx = center.X - image.ActualWidth / 2;
        double dy = center.Y - image.ActualHeight / 2;
        centeredTransformGroup.Children.Add(new TranslateTransform(dx, dy));
        // tranform
        centeredTransformGroup.Children.Add(new MatrixTransform(matrix));
        // move back
        centeredTransformGroup.Children.Add(new TranslateTransform(-dx, -dy));
        transformGroup.Children.Add(centeredTransformGroup);
    }

    private void BtnFlipHorizontal_Click(object sender, RoutedEventArgs e)
    {
        MatrixTransform(1);
    }

    private void BtnFlipVertical_Click(object sender, RoutedEventArgs e)
    {
        MatrixTransform(2);
    }

    private void BtnAnticlockwiseRotate15_Click(object sender, RoutedEventArgs e)
    {
        MatrixTransform(-15);
    }

    private void BtnAnticlockwiseRotate45_Click(object sender, RoutedEventArgs e)
    {
        MatrixTransform(-45);
    }

    private void BtnAnticlockwiseRotate90_Click(object sender, RoutedEventArgs e)
    {
        MatrixTransform(-90);
    }

    private void BtnClockwiseRotate15_Click(object sender, RoutedEventArgs e)
    {
        MatrixTransform(15);
    }

    private void BtnClockwiseRotate45_Click(object sender, RoutedEventArgs e)
    {
        MatrixTransform(45);
    }

    private void BtnClockwiseRotate90_Click(object sender, RoutedEventArgs e)
    {
        MatrixTransform(90);
    }

    // ────────── 颜色按钮（ICA MW_PenColors.ColorSwitchCheck 选区分支：有选区只改选中笔画颜色）──────────

    private void BtnColorBlack_Click(object sender, RoutedEventArgs e) => ApplyColorToSelectedStrokes(0);
    private void BtnColorWhite_Click(object sender, RoutedEventArgs e) => ApplyColorToSelectedStrokes(5);
    private void BtnColorRed_Click(object sender, RoutedEventArgs e) => ApplyColorToSelectedStrokes(1);
    private void BtnColorOrange_Click(object sender, RoutedEventArgs e) => ApplyColorToSelectedStrokes(8);
    private void BtnColorYellow_Click(object sender, RoutedEventArgs e) => ApplyColorToSelectedStrokes(4);
    private void BtnColorGreen_Click(object sender, RoutedEventArgs e) => ApplyColorToSelectedStrokes(11);
    private void BtnColorBlue_Click(object sender, RoutedEventArgs e) => ApplyColorToSelectedStrokes(9);
    private void BtnColorPink_Click(object sender, RoutedEventArgs e) => ApplyColorToSelectedStrokes(6);
    private void BtnColorPurple_Click(object sender, RoutedEventArgs e) => ApplyColorToSelectedStrokes(10);

    /// <summary>改选中笔画颜色（ICA ColorSwitchCheck L54-65 选区分支）：只改 Color，不退出选择模式。</summary>
    private void ApplyColorToSelectedStrokes(int colorIndex)
    {
        if (_selectionInkCanvas == null) return;
        if (!InkToolViewModel.PenColorMap.TryGetValue(colorIndex, out var color))
            return;

        StrokeCollection strokes = _selectionInkCanvas.GetSelectedStrokes();
        if (strokes.Count != 0)
        {
            foreach (Stroke stroke in strokes)
            {
                try
                {
                    stroke.DrawingAttributes.Color = color;
                }
                catch { }
            }
        }
        CommitDrawingAttributesHistoryIfAny();
    }

    // ────────── 选择遮罩手势（ICA L270-362、L445-596）──────────

    bool isGridInkCanvasSelectionCoverMouseDown = false;
    private Point lastMousePoint;

    // ────────── 选区缩放手柄（拖边 = 单轴自由拉伸，拖角 = 等比缩放；墨迹 + 图片共用）──────────

    private SelectionResizeHandle _activeResizeHandle = SelectionResizeHandle.None;
    private Point _lastResizePoint;
    private const double SelectionResizeMinSize = 4.0;

    // ═══ 选区变换手势会话（一次手势合并为一条撤销：点集 + 粗细 + 图片快照）═══

    private bool _selectionTransformGestureActive;
    private readonly Dictionary<Image, ImageTransformSnapshot> _selectionImageInitialSnapshots = new Dictionary<Image, ImageTransformSnapshot>();

    /// <summary>开始一次选区变换手势（鼠标按下 / 触摸第一指落下 / 旋转翻转按钮）。</summary>
    private void BeginSelectionTransformGesture()
    {
        _selectionTransformGestureActive = true;
    }

    /// <summary>在修改图片前记录初始快照（同一手势内每张图只记一次；克隆图片不记）。</summary>
    private void RecordImageSnapshotBeforeMutation(Image image)
    {
        if (!_selectionTransformGestureActive) return;
        if (ImagesSelectionClone.Count != 0 && ImagesSelectionClone.Contains(image)) return;
        if (!_selectionImageInitialSnapshots.ContainsKey(image))
            _selectionImageInitialSnapshots[image] = InkCanvasImageHelper.CaptureImageSnapshot(image);
    }

    /// <summary>结束一次选区变换手势：点集 / 粗细 / 图片快照合并提交为一条 Manipulation 历史。</summary>
    private void EndSelectionTransformGesture()
    {
        if (!_selectionTransformGestureActive) return;
        _selectionTransformGestureActive = false;

        Dictionary<UIElement, Tuple<ImageTransformSnapshot, ImageTransformSnapshot>> imageTransforms = null;
        if (_selectionImageInitialSnapshots.Count > 0)
        {
            var changed = new Dictionary<UIElement, Tuple<ImageTransformSnapshot, ImageTransformSnapshot>>();
            foreach (var pair in _selectionImageInitialSnapshots)
            {
                ImageTransformSnapshot current = InkCanvasImageHelper.CaptureImageSnapshot(pair.Key);
                if (!InkCanvasImageHelper.ImageSnapshotsEqual(pair.Value, current))
                    changed[pair.Key] = new Tuple<ImageTransformSnapshot, ImageTransformSnapshot>(pair.Value, current);
            }
            _selectionImageInitialSnapshots.Clear();
            if (changed.Count > 0) imageTransforms = changed;
        }

        var points = StrokeManipulationHistory;
        var attributes = DrawingAttributesHistory.Count > 0 ? DrawingAttributesHistory : null;
        if ((points != null && points.Count > 0) || attributes != null || imageTransforms != null)
        {
            _viewModel.InkTool.TimeMachine.CommitSelectionTransformHistory(points, attributes, imageTransforms);
            if (points != null)
            {
                foreach (var item in points)
                {
                    StrokeInitialHistory[item.Key] = item.Value.Item2;
                }
            }
        }

        StrokeManipulationHistory = null;
        DrawingAttributesHistory = new Dictionary<Stroke, Tuple<DrawingAttributes, DrawingAttributes>>();
        foreach (var item in DrawingAttributesHistoryFlag)
        {
            item.Value.Clear();
        }
    }

    /// <summary>不提交地复位手势状态（清空选区 / 页面卸载兜底）。</summary>
    private void ResetSelectionTransformGestureState()
    {
        _selectionTransformGestureActive = false;
        _selectionImageInitialSnapshots.Clear();
    }

    /// <summary>取页面画布所在页 Grid 内的手柄层 Canvas（与选择遮罩同级，名称 SelectionResizeCanvas）。</summary>
    private static Canvas? GetPageSelectionResizeCanvas(InkCanvas inkCanvas)
        => inkCanvas.Parent is Panel host
            ? host.Children.OfType<Canvas>().FirstOrDefault(c => c.Name == "SelectionResizeCanvas")
            : null;

    private static SelectionResizeAdorner? GetPageSelectionResizeAdorner(InkCanvas inkCanvas)
    {
        Canvas? canvas = GetPageSelectionResizeCanvas(inkCanvas);
        return canvas == null ? null : SelectionResizeAdorner.GetOrCreate(canvas);
    }

    /// <summary>刷新当前选区的边框/手柄位置（克隆模式下隐藏手柄，走原克隆拖动）。</summary>
    private void RefreshSelectionResizeAdorner()
    {
        if (_selectionInkCanvas == null) return;
        SelectionResizeHelper.HideNativeSelectionAdorner(_selectionInkCanvas);   // 隐藏 WPF 原生选区手柄，避免双套并存
        SelectionResizeAdorner? adorner = GetPageSelectionResizeAdorner(_selectionInkCanvas);
        if (adorner == null) return;
        double scale = _viewModel.DisplayScale;
        if (isStrokeSelectionCloneOn)
        {
            adorner.Update(Rect.Empty, scale);
            return;
        }
        adorner.Update(SelectionResizeHelper.GetSelectionBounds(_selectionInkCanvas), scale);
    }

    /// <summary>命中手柄则进入缩放（克隆模式下不响应手柄）。</summary>
    private bool BeginSelectionResize(Point canvasPoint)
    {
        if (_selectionInkCanvas == null || isStrokeSelectionCloneOn) return false;
        SelectionResizeAdorner? adorner = GetPageSelectionResizeAdorner(_selectionInkCanvas);
        if (adorner == null) return false;
        SelectionResizeHandle handle = adorner.HitTest(canvasPoint);
        if (handle == SelectionResizeHandle.None) return false;
        _activeResizeHandle = handle;
        _lastResizePoint = canvasPoint;
        return true;
    }

    /// <summary>应用一帧缩放：笔画点集 + 笔画粗细 + 选中图片同步按同一矩阵缩放。</summary>
    private void ApplySelectionResize(Vector canvasDelta)
    {
        if (_selectionInkCanvas == null || _activeResizeHandle == SelectionResizeHandle.None) return;
        Rect bounds = SelectionResizeHelper.GetSelectionBounds(_selectionInkCanvas);
        if (!SelectionResizeHelper.TryBuildStep(_activeResizeHandle, bounds, canvasDelta,
                SelectionResizeMinSize, out Matrix m, out double sx, out double sy))
            return;

        foreach (Stroke stroke in _selectionInkCanvas.GetSelectedStrokes())
        {
            stroke.Transform(m, false);
            try
            {
                stroke.DrawingAttributes.Width *= sx;
                stroke.DrawingAttributes.Height *= sy;
            }
            catch { }
        }
        foreach (Image image in InkCanvasImageHelper.GetSelectedImages(_selectionInkCanvas))
        {
            RecordImageSnapshotBeforeMutation(image);
            SelectionResizeHelper.ApplyImageCanvasTransform(image, m);
        }
        updateBorderStrokeSelectionControlLocation();   // 内含手柄层刷新
    }

    /// <summary>结束缩放：复位状态、结束手势并提交合并撤销条目、刷新 UI。</summary>
    private void EndSelectionResize()
    {
        _activeResizeHandle = SelectionResizeHandle.None;
        EndSelectionTransformGesture();
        updateBorderStrokeSelectionControlLocation();
    }

    /// <summary>悬停手柄时的缩放光标（按选区页旋转角 90/270 交换两轴方向）。</summary>
    private void UpdateSelectionResizeCursor(Point canvasPoint, FrameworkElement cover)
    {
        SelectionResizeAdorner? adorner = _selectionInkCanvas == null ? null : GetPageSelectionResizeAdorner(_selectionInkCanvas);
        SelectionResizeHandle handle = adorner == null ? SelectionResizeHandle.None : adorner.HitTest(canvasPoint);

        Cursor? cursor = null;
        bool swapAxes = SelectionPageRotation is 90 or 270;
        switch (handle)
        {
            case SelectionResizeHandle.MiddleLeft:
            case SelectionResizeHandle.MiddleRight:
                cursor = swapAxes ? Cursors.SizeNS : Cursors.SizeWE;
                break;
            case SelectionResizeHandle.TopCenter:
            case SelectionResizeHandle.BottomCenter:
                cursor = swapAxes ? Cursors.SizeWE : Cursors.SizeNS;
                break;
            case SelectionResizeHandle.TopLeft:
            case SelectionResizeHandle.BottomRight:
                cursor = swapAxes ? Cursors.SizeNESW : Cursors.SizeNWSE;
                break;
            case SelectionResizeHandle.TopRight:
            case SelectionResizeHandle.BottomLeft:
                cursor = swapAxes ? Cursors.SizeNWSE : Cursors.SizeNESW;
                break;
        }
        cover.Cursor = cursor;
    }

    private void GridInkCanvasSelectionCover_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_selectionInkCanvas == null) return;
        lastMousePoint = e.GetPosition(_selectionInkCanvas);
        BeginSelectionTransformGesture();   // 按下起到抬起止的手势合并为一条撤销
        if (BeginSelectionResize(lastMousePoint))
        {
            // 拖手柄缩放：遮罩平移不接管；捕获鼠标保证移出遮罩也能继续收到 Move/Up
            isGridInkCanvasSelectionCoverMouseDown = false;
            (sender as UIElement)?.CaptureMouse();
            return;
        }
        isGridInkCanvasSelectionCoverMouseDown = true;
        if (isStrokeSelectionCloneOn)
        {
            StrokeCollection strokes = _selectionInkCanvas.GetSelectedStrokes();
            List<Image> imageList = InkCanvasImageHelper.GetSelectedImages(_selectionInkCanvas);
            isProgramChangeStrokeSelection = true;
            ImagesSelectionClone = InkCanvasImageHelper.CloneSelectedImages(_selectionInkCanvas);
            _selectionInkCanvas.Select(new StrokeCollection());
            StrokesSelectionClone = strokes.Clone();
            _selectionInkCanvas.Strokes.Add(StrokesSelectionClone);
            _selectionInkCanvas.Select(strokes, imageList);
            isProgramChangeStrokeSelection = false;
        }
        else if (lastMousePoint.X < _selectionInkCanvas.GetSelectionBounds().Left ||
        lastMousePoint.Y < _selectionInkCanvas.GetSelectionBounds().Top ||
        lastMousePoint.X > _selectionInkCanvas.GetSelectionBounds().Right ||
        lastMousePoint.Y > _selectionInkCanvas.GetSelectionBounds().Bottom)
        {
            isGridInkCanvasSelectionCoverMouseDown = false;
            _selectionInkCanvas.Select(new StrokeCollection());
            StrokesSelectionClone = new StrokeCollection();
            ImagesSelectionClone = new List<Image>();
        }
    }

    private void GridInkCanvasSelectionCover_MouseMove(object sender, MouseEventArgs e)
    {
        if (_selectionInkCanvas == null) return;
        Point mousePoint = e.GetPosition(_selectionInkCanvas);
        if (_activeResizeHandle != SelectionResizeHandle.None)
        {
            // 拖手柄缩放：只做缩放，不走平移
            Vector d = new Vector(mousePoint.X - _lastResizePoint.X, mousePoint.Y - _lastResizePoint.Y);
            _lastResizePoint = mousePoint;
            if (d.X != 0 || d.Y != 0) ApplySelectionResize(d);
            return;
        }
        if (isGridInkCanvasSelectionCoverMouseDown == false)
        {
            if (sender is FrameworkElement cover) UpdateSelectionResizeCursor(mousePoint, cover);
            return;
        }
        Vector trans = new Vector(mousePoint.X - lastMousePoint.X, mousePoint.Y - lastMousePoint.Y);
        lastMousePoint = mousePoint;
        Rect bounds = _selectionInkCanvas.GetSelectionBounds();
        Point center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        Matrix m = new Matrix();
        // handle images
        List<Image> images = new List<Image>();
        if (ImagesSelectionClone.Count != 0)
        {
            images = ImagesSelectionClone;
        }
        else
        {
            images = InkCanvasImageHelper.GetSelectedImages(_selectionInkCanvas);
        }
        foreach (Image image in images)
        {
            ApplyImageMatrixTransform(image, m, center, trans.X, trans.Y);
        }
        // add Translate
        m.Translate(trans.X, trans.Y);
        // handle strokes
        StrokeCollection strokes = _selectionInkCanvas.GetSelectedStrokes();
        if (StrokesSelectionClone.Count != 0)
        {
            strokes = StrokesSelectionClone;
        }
        foreach (Stroke stroke in strokes)
        {
            stroke.Transform(m, false);
        }
        updateBorderStrokeSelectionControlLocation();
    }

    private void GridInkCanvasSelectionCover_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_selectionInkCanvas == null) return;
        if (_activeResizeHandle != SelectionResizeHandle.None)
        {
            if (sender is UIElement element && element.IsMouseCaptured) element.ReleaseMouseCapture();
            isGridInkCanvasSelectionCoverMouseDown = false;
            EndSelectionResize();   // 内部结束手势并提交合并撤销条目
            return;
        }
        EndSelectionTransformGesture();   // 一次鼠标拖移手势 = 一条撤销
        isGridInkCanvasSelectionCoverMouseDown = false;
        if (InkCanvasImageHelper.IsNotCanvasElementSelected(_selectionInkCanvas))
        {
            HidePageSelectionCover(_selectionInkCanvas);
            BorderStrokeSelectionControl.Visibility = Visibility.Collapsed;
            StrokesSelectionClone = new StrokeCollection();
            ImagesSelectionClone = new List<Image>();
        }
        else
        {
            // PDF 侧恒为"衍至画板"（ICA currentMode==0 分支文案）
            TextSelectionCloneToNewBoard.Text = "衍至画板";
            ShowPageSelectionCover(_selectionInkCanvas);
            BorderStrokeSelectionControl.Visibility = Visibility.Visible;
            StrokesSelectionClone = new StrokeCollection();
            ImagesSelectionClone = new List<Image>();
        }
    }

    double BorderStrokeSelectionControlWidth = 490.0;
    double BorderStrokeSelectionControlHeight = 80.0;
    bool isProgramChangeStrokeSelection = false;

    /// <summary>页面画布选区变化（ICA inkCanvas_SelectionChanged L407-430 等价）。</summary>
    private void PageInkCanvas_SelectionChanged(object sender, EventArgs e)
    {
        if (sender is not InkCanvas inkCanvas)
            return;
        if (_viewModel.InkTool.ActiveTool != InkToolMode.Select)
        {
            // 非选择工具下的选区事件一律按"应清除"处理：堵死模式切换竞态下的一切重显路径
            // （不更新 _selectionInkCanvas：非 Select 工具下该字段应保持 null）
            HidePageSelectionCover(inkCanvas);
            BorderStrokeSelectionControl.Visibility = Visibility.Collapsed;
            return;
        }
        _selectionInkCanvas = inkCanvas;
        if (isProgramChangeStrokeSelection) return;
        if (InkCanvasImageHelper.IsNotCanvasElementSelected(inkCanvas))
        {
            HidePageSelectionCover(inkCanvas);
            BorderStrokeSelectionControl.Visibility = Visibility.Collapsed;
            _activeResizeHandle = SelectionResizeHandle.None;
            ResetSelectionTransformGestureState();
        }
        else
        {
            TextSelectionCloneToNewBoard.Text = "衍至画板";
            ShowPageSelectionCover(inkCanvas);
            BorderStrokeSelectionControl.Visibility = Visibility.Visible;
            IconStrokeSelectionClone.SetResourceReference(TextBlock.ForegroundProperty, "FloatBarForeground");
            ToggleButtonStrokeSelectionClone.IsChecked = false;
            isStrokeSelectionCloneOn = false;
            updateBorderStrokeSelectionControlLocation();
        }
    }

    /// <summary>工具栏定位（ICA updateBorderStrokeSelectionControlLocation L432-443 等价）：
    /// 原版公式与边界 clamp 保留，仅把选区_bounds 从页面坐标经 TransformToVisual 换算成窗口坐标
    /// （页面处于整层 DisplayScale 缩放层，换算自动完成），clamp 用窗口尺寸。</summary>
    private void updateBorderStrokeSelectionControlLocation()
    {
        if (_selectionInkCanvas == null) return;
        Rect bounds = _selectionInkCanvas.GetSelectionBounds();
        Point topLeft = _selectionInkCanvas.TransformToVisual(this).Transform(new Point(bounds.Left, bounds.Top));
        Point bottomRight = _selectionInkCanvas.TransformToVisual(this).Transform(new Point(bounds.Right, bounds.Bottom));

        double borderLeft = (topLeft.X + bottomRight.X - BorderStrokeSelectionControlWidth) / 2;
        double borderTop = bottomRight.Y + 15;
        if (borderLeft < 0) borderLeft = 0;
        if (borderTop < 0) borderTop = 0;
        if (ActualWidth - borderLeft < BorderStrokeSelectionControlWidth || double.IsNaN(borderLeft)) borderLeft = ActualWidth - BorderStrokeSelectionControlWidth;
        if (ActualHeight - borderTop < BorderStrokeSelectionControlHeight || double.IsNaN(borderTop)) borderTop = ActualHeight - BorderStrokeSelectionControlHeight;

        if (borderTop > 60) borderTop -= 60;
        BorderStrokeSelectionControl.Margin = new Thickness(borderLeft, borderTop, 0, 0);
        RefreshSelectionResizeAdorner();
    }

    private void GridInkCanvasSelectionCover_ManipulationStarting(object sender, ManipulationStartingEventArgs e)
    {
        e.Mode = ManipulationModes.All;
    }

    private void GridInkCanvasSelectionCover_ManipulationCompleted(object sender, ManipulationCompletedEventArgs e)
    {
        EndSelectionTransformGesture();   // ICA L450-470：双指/单指触摸变换手势结束 = 一条撤销（点集 + 粗细 + 图片）
    }

    StrokeCollection StrokesSelectionClone = new StrokeCollection();
    List<Image> ImagesSelectionClone = new List<Image>();

    /// <summary>ICA Settings.Gesture.IsEnableTwoFingerRotationOnSelection 默认值（PDF 暂无对应设置项，取默认 false）。</summary>
    private static readonly bool IsEnableTwoFingerRotationOnSelection = false;

    private void GridInkCanvasSelectionCover_ManipulationDelta(object sender, ManipulationDeltaEventArgs e)
    {
        try
        {
            // 单指落在缩放手柄上：本手势只做手柄缩放（第二指加入时 PreviewTouchDown 已复位标志回退双指手势）
            if (_selectionInkCanvas != null && _activeResizeHandle != SelectionResizeHandle.None && dec.Count == 1)
            {
                Vector handleDelta = ToCanvasTranslation(e.DeltaManipulation.Translation);
                if (handleDelta.X != 0 || handleDelta.Y != 0) ApplySelectionResize(handleDelta);
                return;
            }
            if (dec.Count >= 1 && _selectionInkCanvas != null)
            {
                ManipulationDelta md = e.DeltaManipulation;
                // ManipulationDelta 是屏幕坐标：页面视图旋转后需换算回页面画布坐标（否则拖移/缩放方向错轴）
                Vector trans = ToCanvasTranslation(md.Translation);
                double rotate = md.Rotation;
                Vector scale = ToCanvasScale(md.Scale);
                Rect bounds = _selectionInkCanvas.GetSelectionBounds();
                Point center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
                Matrix m = new Matrix();
                // add Scale
                m.ScaleAt(scale.X, scale.Y, center.X, center.Y);
                StrokeCollection strokes = _selectionInkCanvas.GetSelectedStrokes();
                if (StrokesSelectionClone.Count != 0)
                {
                    strokes = StrokesSelectionClone;
                }
                else if (IsEnableTwoFingerRotationOnSelection)
                {
                    // add Rotate
                    m.RotateAt(rotate, center.X, center.Y);
                }
                List<Image> images = new List<Image>();
                if (ImagesSelectionClone.Count != 0)
                {
                    images = ImagesSelectionClone;
                }
                else
                {
                    images = InkCanvasImageHelper.GetSelectedImages(_selectionInkCanvas);
                }
                // handle images
                foreach (Image image in images)
                {
                    ApplyImageMatrixTransform(image, m, center, trans.X, trans.Y);
                }
                // add Translate
                m.Translate(trans.X, trans.Y);
                // handle strokes
                foreach (Stroke stroke in strokes)
                {
                    stroke.Transform(m, false);
                    try
                    {
                        stroke.DrawingAttributes.Width *= scale.X;
                        stroke.DrawingAttributes.Height *= scale.Y;
                    }
                    catch { }
                }
                updateBorderStrokeSelectionControlLocation();
            }
        }
        catch { }
    }

    /// <summary>选区所在页的旋转角（每页独立旋转；非选择状态按 0 处理）。</summary>
    private int SelectionPageRotation
        => _selectionInkCanvas?.DataContext is InkCanvasForPDF.Models.PageModel page ? page.Rotation : 0;

    /// <summary>屏幕坐标位移 → 页面画布坐标（选区页旋转 90/180/270 时反算 R(-θ)；未旋转原样返回）。</summary>
    private Vector ToCanvasTranslation(Vector screenDelta)
    {
        switch (SelectionPageRotation)
        {
            case 90: return new Vector(screenDelta.Y, -screenDelta.X);
            case 180: return new Vector(-screenDelta.X, -screenDelta.Y);
            case 270: return new Vector(-screenDelta.Y, screenDelta.X);
            default: return screenDelta;
        }
    }

    /// <summary>屏幕坐标缩放 → 页面画布坐标缩放（选区页旋转 90/270 时两轴互换）。</summary>
    private Vector ToCanvasScale(Vector screenScale)
        => SelectionPageRotation is 90 or 270
            ? new Vector(screenScale.Y, screenScale.X)
            : screenScale;

    Point lastTouchPointOnGridInkCanvasCover = new Point(0, 0);
    private void GridInkCanvasSelectionCover_PreviewTouchDown(object sender, TouchEventArgs e)
    {
        if (_selectionInkCanvas == null) return;
        dec.Add(e.TouchDevice.Id);
        //设备1个的时候，记录中心点
        if (dec.Count == 1)
        {
            TouchPoint touchPoint = e.GetTouchPoint(null);
            centerPoint = touchPoint.Position;
            lastTouchPointOnGridInkCanvasCover = touchPoint.Position;
            BeginSelectionTransformGesture();   // 第一指落下起到全部抬起止的手势合并为一条撤销

            if (isStrokeSelectionCloneOn)
            {
                StrokeCollection strokes = _selectionInkCanvas.GetSelectedStrokes();
                List<Image> imageList = InkCanvasImageHelper.GetSelectedImages(_selectionInkCanvas);
                isProgramChangeStrokeSelection = true;
                ImagesSelectionClone = InkCanvasImageHelper.CloneSelectedImages(_selectionInkCanvas);
                _selectionInkCanvas.Select(new StrokeCollection());
                StrokesSelectionClone = strokes.Clone();
                _selectionInkCanvas.Strokes.Add(StrokesSelectionClone);
                _selectionInkCanvas.Select(strokes, imageList);
                isProgramChangeStrokeSelection = false;
            }
            else
            {
                BeginSelectionResize(e.GetTouchPoint(_selectionInkCanvas).Position);   // 单指落在手柄 → 进入手柄缩放
            }
        }
        else
        {
            _activeResizeHandle = SelectionResizeHandle.None;   // 第二指加入 → 退出单指手柄缩放，交回双指手势
        }
    }

    private void GridInkCanvasSelectionCover_PreviewTouchUp(object sender, TouchEventArgs e)
    {
        if (_selectionInkCanvas == null) return;
        dec.Remove(e.TouchDevice.Id);
        if (dec.Count >= 1) return;
        EndSelectionTransformGesture();   // 全部手指抬起：结束手势并提交合并撤销条目（先于选区清理）
        if (_activeResizeHandle != SelectionResizeHandle.None)
        {
            // 手柄缩放收尾：不走"点中坐标==抬起坐标"的选区外取消判断
            EndSelectionResize();
            isProgramChangeStrokeSelection = false;
            StrokesSelectionClone = new StrokeCollection();
            ImagesSelectionClone = new List<Image>();
            return;
        }
        isProgramChangeStrokeSelection = false;
        if (lastTouchPointOnGridInkCanvasCover == e.GetTouchPoint(null).Position)
        {
            if (lastTouchPointOnGridInkCanvasCover.X < _selectionInkCanvas.GetSelectionBounds().Left ||
                lastTouchPointOnGridInkCanvasCover.Y < _selectionInkCanvas.GetSelectionBounds().Top ||
                lastTouchPointOnGridInkCanvasCover.X > _selectionInkCanvas.GetSelectionBounds().Right ||
                lastTouchPointOnGridInkCanvasCover.Y > _selectionInkCanvas.GetSelectionBounds().Bottom)
            {
                _selectionInkCanvas.Select(new StrokeCollection());
                StrokesSelectionClone = new StrokeCollection();
                ImagesSelectionClone = new List<Image>();
            }
        }
        else if (InkCanvasImageHelper.IsNotCanvasElementSelected(_selectionInkCanvas))
        {
            HidePageSelectionCover(_selectionInkCanvas);
            BorderStrokeSelectionControl.Visibility = Visibility.Collapsed;
            StrokesSelectionClone = new StrokeCollection();
            ImagesSelectionClone = new List<Image>();
        }
        else
        {
            TextSelectionCloneToNewBoard.Text = "衍至画板";
            ShowPageSelectionCover(_selectionInkCanvas);
            BorderStrokeSelectionControl.Visibility = Visibility.Visible;
            StrokesSelectionClone = new StrokeCollection();
            ImagesSelectionClone = new List<Image>();
        }
    }

    // ────────── 选择撤销历史（ICA MW_TimeMachine.cs L220-340 移植）──────────

    /// <summary>触摸设备 id 列表（ICA MW_TouchEvents.cs dec 同名字段；选择遮罩双指变换用）。</summary>
    private List<int> dec = new List<int>();
    private System.Windows.Point centerPoint;
    private Dictionary<Stroke, Tuple<StylusPointCollection, StylusPointCollection>>? StrokeManipulationHistory;
    private Dictionary<Stroke, StylusPointCollection> StrokeInitialHistory = new Dictionary<Stroke, StylusPointCollection>();
    private Dictionary<Stroke, Tuple<DrawingAttributes, DrawingAttributes>> DrawingAttributesHistory = new Dictionary<Stroke, Tuple<DrawingAttributes, DrawingAttributes>>();
    private Dictionary<Guid, List<Stroke>> DrawingAttributesHistoryFlag = new Dictionary<Guid, List<Stroke>>()
    {
        { DrawingAttributeIds.Color, new List<Stroke>() },
        { DrawingAttributeIds.DrawingFlags, new List<Stroke>() },
        { DrawingAttributeIds.IsHighlighter, new List<Stroke>() },
        { DrawingAttributeIds.StylusHeight, new List<Stroke>() },
        { DrawingAttributeIds.StylusTip, new List<Stroke>() },
        { DrawingAttributeIds.StylusTipTransform, new List<Stroke>() },
        { DrawingAttributeIds.StylusWidth, new List<Stroke>() }
    };

    /// <summary>笔画属性变化追踪（ICA Stroke_DrawingAttributesChanged 原样）：粗细/改色先入累加器，操作结束统一提交。</summary>
    private void Stroke_DrawingAttributesChanged(object sender, PropertyDataChangedEventArgs e)
    {
        var key = sender as Stroke;
        if (key == null) return;
        if (_strokePage.TryGetValue(key, out var attrPage)) MarkPdfDirty(attrPage);   // 改色/粗细不走 StrokesChanged，不标就丢（D3）
        if (_currentCommitType == CommitReason.CodeInput)
            return;   // 回放门：撤销/重做应用属性时不记新历史（否则会把"撤销"本身记成一步）
        // 克隆手势中的克隆笔画不记属性历史：撤销语义 = 整体删除克隆，不单步回退
        if (StrokesSelectionClone.Count != 0 && StrokesSelectionClone.Contains(key)) return;
        var currentValue = key.DrawingAttributes.Clone();
        DrawingAttributesHistory.TryGetValue(key, out var previousTuple);
        var previousValue = previousTuple?.Item1 ?? currentValue.Clone();
        var needUpdateValue = !DrawingAttributesHistoryFlag[e.PropertyGuid].Contains(key);
        if (needUpdateValue)
        {
            DrawingAttributesHistoryFlag[e.PropertyGuid].Add(key);
        }
        if (e.PropertyGuid == DrawingAttributeIds.Color && needUpdateValue)
        {
            previousValue.Color = (Color)e.PreviousValue;
        }
        if (e.PropertyGuid == DrawingAttributeIds.IsHighlighter && needUpdateValue)
        {
            previousValue.IsHighlighter = (bool)e.PreviousValue;
        }
        if (e.PropertyGuid == DrawingAttributeIds.StylusHeight && needUpdateValue)
        {
            previousValue.Height = (double)e.PreviousValue;
        }
        if (e.PropertyGuid == DrawingAttributeIds.StylusWidth && needUpdateValue)
        {
            previousValue.Width = (double)e.PreviousValue;
        }
        if (e.PropertyGuid == DrawingAttributeIds.StylusTip && needUpdateValue)
        {
            previousValue.StylusTip = (StylusTip)e.PreviousValue;
        }
        if (e.PropertyGuid == DrawingAttributeIds.StylusTipTransform && needUpdateValue)
        {
            previousValue.StylusTipTransform = (Matrix)e.PreviousValue;
        }
        if (e.PropertyGuid == DrawingAttributeIds.DrawingFlags && needUpdateValue)
        {
            previousValue.IgnorePressure = (bool)e.PreviousValue;
        }
        DrawingAttributesHistory[key] = new Tuple<DrawingAttributes, DrawingAttributes>(previousValue, currentValue);
    }

    /// <summary>选择变换点集追踪（ICA Stroke_StylusPointsChanged 原样，inkCanvas → _selectionInkCanvas）：
    /// 变换中的笔画数达到选区/全页笔画数且无触摸按住时提交一条 Manipulation 历史。</summary>
    private void Stroke_StylusPointsChanged(object? sender, EventArgs e)
    {
        if (!(sender is Stroke stroke)) return;
        if (_strokePage.TryGetValue(stroke, out var dragPage)) MarkPdfDirty(dragPage);   // 选中拖移/变换改点集，不走 StrokesChanged（D3）
        if (_currentCommitType == CommitReason.CodeInput)
        {
            StrokeInitialHistory[stroke] = stroke.StylusPoints.Clone();   // 回放：只跟基线，不记 Manipulation
            return;
        }
        // 克隆笔画的拖移不进 Manipulation 累加器（逐帧 Transform 会刷屏提交，盖住"新增克隆"条目）；
        // 基线跟上当前位置，避免手势结束后首次移动该克隆撤销回退到拖前位置
        if (StrokesSelectionClone.Count != 0 && StrokesSelectionClone.Contains(stroke))
        {
            StrokeInitialHistory[stroke] = stroke.StylusPoints.Clone();
            return;
        }
        var selectedStrokes = _selectionInkCanvas?.GetSelectedStrokes();
        var count = selectedStrokes?.Count ?? 0;
        if (count == 0 && _selectionInkCanvas != null) count = _selectionInkCanvas.Strokes.Count;
        if (StrokeManipulationHistory == null)
        {
            StrokeManipulationHistory = new Dictionary<Stroke, Tuple<StylusPointCollection, StylusPointCollection>>();
        }
        if (!StrokeInitialHistory.TryGetValue(stroke, out var initial))
            return;
        StrokeManipulationHistory[stroke] =
            new Tuple<StylusPointCollection, StylusPointCollection>(initial, stroke.StylusPoints.Clone());
        if (!_selectionTransformGestureActive && (StrokeManipulationHistory.Count == count || sender == null) && dec.Count == 0)
        {
            _viewModel.InkTool.TimeMachine.CommitStrokeManipulationHistory(StrokeManipulationHistory);
            foreach (var item in StrokeManipulationHistory)
            {
                StrokeInitialHistory[item.Key] = item.Value.Item2;
            }
            StrokeManipulationHistory = null;
        }
    }

    private void Stroke_StylusPointsReplaced(object sender, StylusPointsReplacedEventArgs e)
    {
        if (sender is Stroke stroke)
        {
            if (_strokePage.TryGetValue(stroke, out var replacedPage)) MarkPdfDirty(replacedPage);   // 同上（D3）
            StrokeInitialHistory[stroke] = e.NewStylusPoints.Clone();
        }
    }

    /// <summary>有待提交的笔画属性历史时统一提交并复位标志（ICA DrawingAttributesHistory 提交段等价）。</summary>
    private void CommitDrawingAttributesHistoryIfAny()
    {
        if (DrawingAttributesHistory.Count > 0)
        {
            _viewModel.InkTool.TimeMachine.CommitStrokeDrawingAttributesHistory(DrawingAttributesHistory);
            DrawingAttributesHistory = new Dictionary<Stroke, Tuple<DrawingAttributes, DrawingAttributes>>();
            foreach (var item in DrawingAttributesHistoryFlag)
            {
                item.Value.Clear();
            }
        }
    }

    // ────────── 页面遮罩定位辅助（PDF 多页适配）──────────

    /// <summary>取页面画布所在页 Grid 内的选择遮罩（遮罩在 DataTemplate 内逐页实例化，按 Name 匹配）。</summary>
    private static Grid? GetPageSelectionCover(InkCanvas inkCanvas)
        => inkCanvas.Parent is Panel host
            ? host.Children.OfType<Grid>().FirstOrDefault(c => c.Name == "GridInkCanvasSelectionCover")
            : null;

    private static void ShowPageSelectionCover(InkCanvas inkCanvas)
    {
        if (GetPageSelectionCover(inkCanvas) is { } cover)
            cover.Visibility = Visibility.Visible;
    }

    private static void HidePageSelectionCover(InkCanvas inkCanvas)
    {
        if (GetPageSelectionCover(inkCanvas) is { } cover)
            cover.Visibility = Visibility.Collapsed;
    }

    /// <summary>是否任意页面有选区遮罩可见（捏合缩放守卫用：双指让位给选区变换，对齐 ICA）。</summary>
    private bool IsAnySelectionCoverVisible
        => _pageInkCanvases.Any(c => GetPageSelectionCover(c)?.Visibility == Visibility.Visible);

    /// <summary>按笔画反查所属页笔画集合（撤销回放用：Manipulation/DrawingAttributes 条目不带 TargetStrokes）。</summary>
    private StrokeCollection? ResolveStrokeCollection(Stroke stroke)
        => _trackedStrokePages.Keys.FirstOrDefault(k => k.Contains(stroke));

    /// <summary>已是选择模式后再次点击选择按钮：全选当前显示页全部墨迹（笔画 + 图片，
    /// ICA BtnSelect_Click 语义，对齐画板侧）；已全选则清除选区。本页之外的页选区一并复位。</summary>
    public void ToggleSelectAllCurrentPageInk()
    {
        if (_viewModel.InkTool.ActiveTool != InkToolMode.Select) return;
        if (_viewModel.CurrentPage < 1 || _viewModel.CurrentPage > _viewModel.Pages.Count) return;
        var page = _viewModel.Pages[_viewModel.CurrentPage - 1];
        var canvas = _pageInkCanvases.FirstOrDefault(c => c.DataContext == page);
        if (canvas == null) return;                       // 当前页画布未加载：无墨迹可选，no-op

        bool allSelected = canvas.GetSelectedStrokes().Count == canvas.Strokes.Count;   // 画板同款 count 比较（含 0==0）
        ClearPdfSelection();                              // 本页之外的选区/选择 UI 一并复位；已全选时即“清除”
        if (allSelected) return;

        StrokeCollection selected = new StrokeCollection();
        foreach (Stroke stroke in canvas.Strokes)
        {
            if (stroke.GetBounds().Width > 0 && stroke.GetBounds().Height > 0)   // 画板同款过滤
                selected.Add(stroke);
        }
        canvas.Select(selected, canvas.Children.OfType<Image>());   // 笔画 + 图片（画板 selectedElements 同款）
    }

    /// <summary>清空所有页面选区并隐藏选择 UI，复位全部选择状态（切出选择工具时调用）。</summary>
    private void ClearPdfSelection()
    {
        foreach (var canvas in _pageInkCanvases.ToList())
        {
            try
            {
                canvas.Select(new StrokeCollection());
            }
            catch
            {
                // 已卸载/分离画布可能抛异常：选区清理失败也不得中断后续遮罩隐藏
            }
            HidePageSelectionCover(canvas);
        }
        _selectionInkCanvas = null;
        BorderStrokeSelectionControl.Visibility = Visibility.Collapsed;
        _activeResizeHandle = SelectionResizeHandle.None;
        ResetSelectionTransformGestureState();
        StrokeManipulationHistory = null;
        // 克隆模式与手势状态全套复位（ICA 切工具即退出选择语义）
        isStrokeSelectionCloneOn = false;
        ToggleButtonStrokeSelectionClone.IsChecked = false;
        IconStrokeSelectionClone.SetResourceReference(TextBlock.ForegroundProperty, "FloatBarForeground");
        StrokesSelectionClone = new StrokeCollection();
        ImagesSelectionClone = new List<Image>();
        dec.Clear();
        isGridInkCanvasSelectionCoverMouseDown = false;
        isProgramChangeStrokeSelection = false;
        lastTouchPointOnGridInkCanvasCover = new Point(0, 0);
    }

    /// <summary>强制同步所有页面画布的 EditingMode（工具切换确定性兜底，不依赖绑定更新时序）：
    /// 值不一致的画布按 CommitPendingPdfStroke 同款"清绑定→赋值→还原绑定"手法处理。</summary>
    private void SyncPageEditingModes()
    {
        // 多指书写（含运行时临时多指书写）固定 None，由叠加层自绘自提交；多指书写 + 橡皮固定 None 由多指手动橡皮引擎接管；
        // 不能同步回 Ink/原生命名擦除模式破坏单一管线
        var desired = (IsMultiFingerSelfDraw || IsMultiFingerManualEraser)
            ? InkCanvasEditingMode.None
            : _viewModel.InkTool.EditingMode;
        var modeProperty = InkCanvas.EditingModeProperty;
        foreach (var canvas in _pageInkCanvases)
        {
            if (canvas.EditingMode == desired)
                continue;
            var binding = BindingOperations.GetBindingExpression(canvas, modeProperty);
            if (binding != null)
                BindingOperations.ClearBinding(canvas, modeProperty);
            canvas.EditingMode = desired;
            if (binding != null)
                BindingOperations.SetBinding(canvas, modeProperty, binding.ParentBinding);
        }
    }
}
