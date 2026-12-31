#nullable disable warnings

using InkCanvasForPDF.Board.Helpers;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Point = System.Windows.Point;

namespace InkCanvasForPDF.Board
{
    public partial class BoardView
    {
        #region Floating Control

        object lastBorderMouseDownObject;

        private void Border_MouseDown(object sender, MouseButtonEventArgs e)
        {
            lastBorderMouseDownObject = sender;
        }

        bool isStrokeSelectionCloneOn = false;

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
            if (!InkCanvasImageHelper.IsNotCanvasElementSelected(inkCanvas))
                updateBorderStrokeSelectionControlLocation();   // 克隆模式切换 → 手柄显隐跟随
        }

        private void BorderStrokeSelectionCloneToBoardOrNewPage_Click(object sender, RoutedEventArgs e)
        {
            if (currentMode == 0)
            {
                var strokes = inkCanvas.GetSelectedStrokes();
                inkCanvas.Select(new StrokeCollection());
                strokes = strokes.Clone();
                ImageBlackboard_Click(null, null);
                inkCanvas.Strokes.Add(strokes);
            }
            else
            {
                var strokes = inkCanvas.GetSelectedStrokes();
                var images = InkCanvasImageHelper.GetSelectedImages(inkCanvas)
                    .Select(CloneImageForTransfer)
                    .ToList();
                inkCanvas.Select(new StrokeCollection());
                strokes = strokes.Clone();
                BtnWhiteBoardAdd_Click(null, null);
                inkCanvas.Strokes.Add(strokes);
                foreach (var image in images)
                    inkCanvas.Children.Add(image);
                if (images.Count > 0)
                    MarkBoardImagesDirty();   // 新页图片写入槽位并去抖持久化
            }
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
            foreach (Stroke stroke in inkCanvas.GetSelectedStrokes())
            {
                stroke.DrawingAttributes.Width = inkCanvas.DefaultDrawingAttributes.Width;
                stroke.DrawingAttributes.Height = inkCanvas.DefaultDrawingAttributes.Height;
            }
            // 属性改完立即入撤销（与 ChangeSelectedStrokeThickness 同款）
            if (DrawingAttributesHistory.Count > 0)
            {
                timeMachine.CommitStrokeDrawingAttributesHistory(DrawingAttributesHistory);
                DrawingAttributesHistory = new Dictionary<Stroke, Tuple<DrawingAttributes, DrawingAttributes>>();
                foreach (var item in DrawingAttributesHistoryFlag)
                {
                    item.Value.Clear();
                }
            }
        }

        private void BorderStrokeSelectionDelete_Click(object sender, RoutedEventArgs e)
        {
            SymbolIconDelete_MouseUp(sender, e);
        }

        private void BtnStrokeSelectionSaveToImage_Click(object sender, RoutedEventArgs e)
        {
            StrokeCollection selectedStrokes = inkCanvas.GetSelectedStrokes();

            if (selectedStrokes.Count > 0)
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

                SaveFileDialog saveFileDialog = new SaveFileDialog();
                saveFileDialog.Filter = "PNG Images|*.png";
                saveFileDialog.Title = "Save Selected Ink as PNG";
                saveFileDialog.FileName = DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss-fff");

                if (saveFileDialog.ShowDialog() == true)
                {
                    PngBitmapEncoder encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(renderTarget));

                    using (FileStream fileStream = new FileStream(saveFileDialog.FileName, FileMode.Create))
                    {
                        encoder.Save(fileStream);
                    }
                }
            }
        }

        private void ChangeSelectedStrokeThickness(double multipler)
        {
            foreach (Stroke stroke in inkCanvas.GetSelectedStrokes())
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
            if (DrawingAttributesHistory.Count > 0)
            {
                timeMachine.CommitStrokeDrawingAttributesHistory(DrawingAttributesHistory);
                DrawingAttributesHistory = new Dictionary<Stroke, Tuple<DrawingAttributes, DrawingAttributes>>();
                foreach (var item in DrawingAttributesHistoryFlag)
                {
                    item.Value.Clear();
                }
            }
        }

        private void MatrixTransform(int type)
        {
            Matrix m = new Matrix();
            Point center = new Point(inkCanvas.GetSelectionBounds().Left + inkCanvas.GetSelectionBounds().Width / 2,
                inkCanvas.GetSelectionBounds().Top + inkCanvas.GetSelectionBounds().Height / 2);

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
            StrokeCollection targetStrokes = inkCanvas.GetSelectedStrokes();
            foreach (Stroke stroke in targetStrokes)
            {
                stroke.Transform(m, false);
            }

            List<Image> selectedImages = InkCanvasImageHelper.GetSelectedImages(inkCanvas);
            foreach (Image image in selectedImages)
            {
                ApplyImageMatrixTransform(image, m, center);
            }
            EndSelectionTransformGesture();   // 一次旋转/翻转 = 一条撤销（点集 + 粗细 + 图片）

            if (selectedImages.Count > 0)
                MarkBoardImagesDirty();   // 图片旋转/翻转/缩放后标记存档
            if (!InkCanvasImageHelper.IsNotCanvasElementSelected(inkCanvas))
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

        #endregion

        bool isGridInkCanvasSelectionCoverMouseDown = false;
        private Point lastMousePoint;

        #region 选区缩放手柄（拖边 = 单轴自由拉伸，拖角 = 等比缩放；墨迹 + 图片共用）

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

        /// <summary>在修改图片前记录初始快照（同一手势内每张图只记一次；克隆图片不记，撤销语义=删除克隆）。</summary>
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
                timeMachine.CommitSelectionTransformHistory(points, attributes, imageTransforms);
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
            if (imageTransforms != null) MarkBoardImagesDirty();
        }

        /// <summary>刷新当前选区的边框/手柄位置（画板无显示缩放：倍率恒 1；克隆模式隐藏手柄）。</summary>
        private void RefreshSelectionResizeAdorner()
        {
            SelectionResizeHelper.HideNativeSelectionAdorner(inkCanvas);   // 隐藏 WPF 原生选区手柄，避免双套并存
            SelectionResizeAdorner adorner = SelectionResizeAdorner.GetOrCreate(SelectionResizeCanvas);
            if (isStrokeSelectionCloneOn)
            {
                adorner.Update(Rect.Empty, 1.0);
                return;
            }
            adorner.Update(SelectionResizeHelper.GetSelectionBounds(inkCanvas), 1.0);
        }

        /// <summary>命中手柄则进入缩放（克隆模式下不响应手柄）。</summary>
        private bool BeginSelectionResize(Point canvasPoint)
        {
            if (isStrokeSelectionCloneOn) return false;
            SelectionResizeAdorner adorner = SelectionResizeAdorner.GetOrCreate(SelectionResizeCanvas);
            SelectionResizeHandle handle = adorner.HitTest(canvasPoint);
            if (handle == SelectionResizeHandle.None) return false;
            _activeResizeHandle = handle;
            _lastResizePoint = canvasPoint;
            return true;
        }

        /// <summary>应用一帧缩放：笔画点集 + 笔画粗细 + 选中图片同步按同一矩阵缩放。</summary>
        private void ApplySelectionResize(Vector canvasDelta)
        {
            if (_activeResizeHandle == SelectionResizeHandle.None) return;
            Rect bounds = SelectionResizeHelper.GetSelectionBounds(inkCanvas);
            if (!SelectionResizeHelper.TryBuildStep(_activeResizeHandle, bounds, canvasDelta,
                    SelectionResizeMinSize, out Matrix m, out double sx, out double sy))
                return;

            foreach (Stroke stroke in inkCanvas.GetSelectedStrokes())
            {
                stroke.Transform(m, false);
                try
                {
                    stroke.DrawingAttributes.Width *= sx;
                    stroke.DrawingAttributes.Height *= sy;
                }
                catch { }
            }
            foreach (Image image in InkCanvasImageHelper.GetSelectedImages(inkCanvas))
            {
                RecordImageSnapshotBeforeMutation(image);
                SelectionResizeHelper.ApplyImageCanvasTransform(image, m);
            }
            updateBorderStrokeSelectionControlLocation();   // 内含手柄层刷新
        }

        /// <summary>结束缩放：复位状态、结束手势并提交合并撤销条目、图片标脏、刷新 UI。</summary>
        private void EndSelectionResize()
        {
            _activeResizeHandle = SelectionResizeHandle.None;
            EndSelectionTransformGesture();
            if (InkCanvasImageHelper.GetSelectedImages(inkCanvas).Count > 0)
                MarkBoardImagesDirty();
            updateBorderStrokeSelectionControlLocation();
        }

        /// <summary>悬停手柄时的缩放光标（画板无页面旋转：直接映射）。</summary>
        private void UpdateSelectionResizeCursor(Point canvasPoint, FrameworkElement cover)
        {
            SelectionResizeAdorner adorner = SelectionResizeAdorner.GetOrCreate(SelectionResizeCanvas);
            SelectionResizeHandle handle = adorner.HitTest(canvasPoint);
            Cursor cursor = null;
            switch (handle)
            {
                case SelectionResizeHandle.MiddleLeft:
                case SelectionResizeHandle.MiddleRight:
                    cursor = Cursors.SizeWE;
                    break;
                case SelectionResizeHandle.TopCenter:
                case SelectionResizeHandle.BottomCenter:
                    cursor = Cursors.SizeNS;
                    break;
                case SelectionResizeHandle.TopLeft:
                case SelectionResizeHandle.BottomRight:
                    cursor = Cursors.SizeNWSE;
                    break;
                case SelectionResizeHandle.TopRight:
                case SelectionResizeHandle.BottomLeft:
                    cursor = Cursors.SizeNESW;
                    break;
            }
            cover.Cursor = cursor;
        }

        #endregion

        private void GridInkCanvasSelectionCover_MouseDown(object sender, MouseButtonEventArgs e)
        {
            lastMousePoint = e.GetPosition(inkCanvas);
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
                StrokeCollection strokes = inkCanvas.GetSelectedStrokes();
                List<Image> imageList = InkCanvasImageHelper.GetSelectedImages(inkCanvas);
                isProgramChangeStrokeSelection = true;
                ImagesSelectionClone = InkCanvasImageHelper.CloneSelectedImages(inkCanvas);
                inkCanvas.Select(new StrokeCollection());
                StrokesSelectionClone = strokes.Clone();
                var prevCommitType = _currentCommitType;
                _currentCommitType = CommitReason.CodeInput;   // 抑制 Strokes.Add 自动 UserInput 提交，统一手写合并条目（笔画+图片）
                try { inkCanvas.Strokes.Add(StrokesSelectionClone); }
                finally { _currentCommitType = prevCommitType; }
                inkCanvas.Select(strokes, imageList);
                isProgramChangeStrokeSelection = false;
                timeMachine.CommitSelectionCloneHistory(StrokesSelectionClone, ImagesSelectionClone);
                if (imageList.Count > 0) MarkBoardImagesDirty();   // 克隆产生的图片需要存档
                else InkChanged?.Invoke();
            }
            else if (lastMousePoint.X < inkCanvas.GetSelectionBounds().Left ||
            lastMousePoint.Y < inkCanvas.GetSelectionBounds().Top ||
            lastMousePoint.X > inkCanvas.GetSelectionBounds().Right ||
            lastMousePoint.Y > inkCanvas.GetSelectionBounds().Bottom)
            {
                isGridInkCanvasSelectionCoverMouseDown = false;
                inkCanvas.Select(new StrokeCollection());
                StrokesSelectionClone = new StrokeCollection();
                ImagesSelectionClone = new List<Image>();
            }
        }

        private void GridInkCanvasSelectionCover_MouseMove(object sender, MouseEventArgs e)
        {
            Point mousePoint = e.GetPosition(inkCanvas);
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
            Rect bounds = inkCanvas.GetSelectionBounds();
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
                images = InkCanvasImageHelper.GetSelectedImages(inkCanvas);
            }
            foreach (Image image in images)
            {
                ApplyImageMatrixTransform(image, m, center, trans.X, trans.Y);
            }
            // add Translate
            m.Translate(trans.X, trans.Y);
            // handle strokes
            StrokeCollection strokes = inkCanvas.GetSelectedStrokes();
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
            if (_activeResizeHandle != SelectionResizeHandle.None)
            {
                if (sender is UIElement element && element.IsMouseCaptured) element.ReleaseMouseCapture();
                isGridInkCanvasSelectionCoverMouseDown = false;
                EndSelectionResize();   // 内部结束手势并提交合并撤销条目
                return;
            }
            EndSelectionTransformGesture();   // 一次鼠标拖移手势 = 一条撤销
            isGridInkCanvasSelectionCoverMouseDown = false;
            if (InkCanvasImageHelper.IsNotCanvasElementSelected(inkCanvas))
            {
                GridInkCanvasSelectionCover.Visibility = Visibility.Collapsed;
                StrokesSelectionClone = new StrokeCollection();
                ImagesSelectionClone = new List<Image>();
            }
            else
            {
                if (currentMode == 0)
                {
                    TextSelectionCloneToNewBoard.Text = "衍至画板";
                }
                else
                {
                    TextSelectionCloneToNewBoard.Text = "衍至新页";
                }
                GridInkCanvasSelectionCover.Visibility = Visibility.Visible;
                StrokesSelectionClone = new StrokeCollection();
                ImagesSelectionClone = new List<Image>();
            }
            // 拖动结束后图片位置已变，标记存档（选择遮罩 MouseUp 覆盖鼠标与触摸拖动两条路径）
            if (InkCanvasImageHelper.GetSelectedImages(inkCanvas).Count > 0)
                MarkBoardImagesDirty();
        }

        private void BtnSelect_Click(object sender, RoutedEventArgs e)
        {
            _mediaInsertTempSelect = false;   // 手动点选择工具 = 用户接管，之后不再自动切回
            forceEraser = true;
            drawingShapeMode = 0;
            inkCanvas.IsManipulationEnabled = false;
            if (inkCanvas.EditingMode == InkCanvasEditingMode.Select)
            {
                if (inkCanvas.GetSelectedStrokes().Count == inkCanvas.Strokes.Count)
                {
                    inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
                    inkCanvas.EditingMode = InkCanvasEditingMode.Select;
                }
                else
                {
                    StrokeCollection selectedStrokes = new StrokeCollection();
                    foreach (Stroke stroke in inkCanvas.Strokes)
                    {
                        if (stroke.GetBounds().Width > 0 && stroke.GetBounds().Height > 0)
                        {
                            selectedStrokes.Add(stroke);
                        }
                    }
                    List<UIElement> selectedElements = new List<UIElement>();
                    foreach (UIElement element in inkCanvas.Children)
                    {
                        if (element is Image)
                        {
                            selectedElements.Add(element);
                        }
                    }
                    inkCanvas.Select(selectedStrokes, selectedElements);
                }
            }
            else
            {
                inkCanvas.EditingMode = InkCanvasEditingMode.Select;
            }
        }

        double BorderStrokeSelectionControlWidth = 490.0;
        double BorderStrokeSelectionControlHeight = 80.0;
        bool isProgramChangeStrokeSelection = false;

        private void inkCanvas_SelectionChanged(object sender, EventArgs e)
        {
            if (isProgramChangeStrokeSelection) return;
            if (InkCanvasImageHelper.IsNotCanvasElementSelected(inkCanvas))
            {
                GridInkCanvasSelectionCover.Visibility = Visibility.Collapsed;
                _activeResizeHandle = SelectionResizeHandle.None;
                _selectionTransformGestureActive = false;
                _selectionImageInitialSnapshots.Clear();
                RestoreToolAfterMediaInsert();   // 插入媒体后点空白取消选中 → 切回插入前的工具
            }
            else
            {
                _mediaInsertTempSelect = false;  // 用户手动选中了对象：取消临时态，不再自动切回
                if (currentMode == 0)
                {
                    TextSelectionCloneToNewBoard.Text = "衍至画板";
                }
                else
                {
                    TextSelectionCloneToNewBoard.Text = "衍至新页";
                }
                GridInkCanvasSelectionCover.Visibility = Visibility.Visible;
                IconStrokeSelectionClone.SetResourceReference(TextBlock.ForegroundProperty, "FloatBarForeground");
                ToggleButtonStrokeSelectionClone.IsChecked = false;
                isStrokeSelectionCloneOn = false;
                updateBorderStrokeSelectionControlLocation();
            }
        }

        private void updateBorderStrokeSelectionControlLocation()
        {
            double borderLeft = (inkCanvas.GetSelectionBounds().Left + inkCanvas.GetSelectionBounds().Right - BorderStrokeSelectionControlWidth) / 2;
            double borderTop = inkCanvas.GetSelectionBounds().Bottom + 15;
            if (borderLeft < 0) borderLeft = 0;
            if (borderTop < 0) borderTop = 0;
            if (Width - borderLeft < BorderStrokeSelectionControlWidth || double.IsNaN(borderLeft)) borderLeft = Width - BorderStrokeSelectionControlWidth;
            if (Height - borderTop < BorderStrokeSelectionControlHeight || double.IsNaN(borderTop)) borderTop = Height - BorderStrokeSelectionControlHeight;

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
            EndSelectionTransformGesture();   // 一次双指/单指触摸变换手势 = 一条撤销（点集 + 粗细 + 图片）
        }

        StrokeCollection StrokesSelectionClone = new StrokeCollection();
        List<Image> ImagesSelectionClone = new List<Image>();

        private void GridInkCanvasSelectionCover_ManipulationDelta(object sender, ManipulationDeltaEventArgs e)
        {
            try
            {
                // 单指落在缩放手柄上：本手势只做手柄缩放（第二指加入时 PreviewTouchDown 已复位标志回退双指手势）
                if (_activeResizeHandle != SelectionResizeHandle.None && dec.Count == 1)
                {
                    Vector handleDelta = e.DeltaManipulation.Translation;
                    if (handleDelta.X != 0 || handleDelta.Y != 0) ApplySelectionResize(handleDelta);
                    return;
                }
                if (dec.Count >= 1)
                {
                    ManipulationDelta md = e.DeltaManipulation;
                    Vector trans = md.Translation;
                    double rotate = md.Rotation;
                    Vector scale = md.Scale;
                    Rect bounds = inkCanvas.GetSelectionBounds();
                    Point center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
                    Matrix m = new Matrix();
                    // add Scale
                    m.ScaleAt(scale.X, scale.Y, center.X, center.Y);
                    StrokeCollection strokes = inkCanvas.GetSelectedStrokes();
                    if (StrokesSelectionClone.Count != 0)
                    {
                        strokes = StrokesSelectionClone;
                    }
                    else if (Settings.Gesture.IsEnableTwoFingerRotationOnSelection)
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
                        images = InkCanvasImageHelper.GetSelectedImages(inkCanvas);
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
                            stroke.DrawingAttributes.Width *= md.Scale.X;
                            stroke.DrawingAttributes.Height *= md.Scale.Y;
                        }
                        catch { }
                    }
                    updateBorderStrokeSelectionControlLocation();
                }
            }
            catch { }
        }

        Point lastTouchPointOnGridInkCanvasCover = new Point(0, 0);
        private void GridInkCanvasSelectionCover_PreviewTouchDown(object sender, TouchEventArgs e)
        {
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
                    StrokeCollection strokes = inkCanvas.GetSelectedStrokes();
                    List<Image> imageList = InkCanvasImageHelper.GetSelectedImages(inkCanvas);
                    isProgramChangeStrokeSelection = true;
                    ImagesSelectionClone = InkCanvasImageHelper.CloneSelectedImages(inkCanvas);
                    inkCanvas.Select(new StrokeCollection());
                    StrokesSelectionClone = strokes.Clone();
                    var prevCommitType = _currentCommitType;
                    _currentCommitType = CommitReason.CodeInput;   // 抑制 Strokes.Add 自动 UserInput 提交，统一手写合并条目（笔画+图片）
                    try { inkCanvas.Strokes.Add(StrokesSelectionClone); }
                    finally { _currentCommitType = prevCommitType; }
                    inkCanvas.Select(strokes, imageList);
                    isProgramChangeStrokeSelection = false;
                    timeMachine.CommitSelectionCloneHistory(StrokesSelectionClone, ImagesSelectionClone);
                    if (imageList.Count > 0) MarkBoardImagesDirty();
                    else InkChanged?.Invoke();
                }
                else
                {
                    BeginSelectionResize(e.GetTouchPoint(inkCanvas).Position);   // 单指落在手柄 → 进入手柄缩放
                }
            }
            else
            {
                _activeResizeHandle = SelectionResizeHandle.None;   // 第二指加入 → 退出单指手柄缩放，交回双指手势
            }
        }

        private void GridInkCanvasSelectionCover_PreviewTouchUp(object sender, TouchEventArgs e)
        {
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
                if (lastTouchPointOnGridInkCanvasCover.X < inkCanvas.GetSelectionBounds().Left ||
                    lastTouchPointOnGridInkCanvasCover.Y < inkCanvas.GetSelectionBounds().Top ||
                    lastTouchPointOnGridInkCanvasCover.X > inkCanvas.GetSelectionBounds().Right ||
                    lastTouchPointOnGridInkCanvasCover.Y > inkCanvas.GetSelectionBounds().Bottom)
                {
                    inkCanvas.Select(new StrokeCollection());
                    StrokesSelectionClone = new StrokeCollection();
                    ImagesSelectionClone = new List<Image>();
                }
            }
            else if (InkCanvasImageHelper.IsNotCanvasElementSelected(inkCanvas))
            {
                GridInkCanvasSelectionCover.Visibility = Visibility.Collapsed;
                StrokesSelectionClone = new StrokeCollection();
                ImagesSelectionClone = new List<Image>();
            }
            else
            {
                if (currentMode == 0)
                {
                    TextSelectionCloneToNewBoard.Text = "衍至画板";
                }
                else
                {
                    TextSelectionCloneToNewBoard.Text = "衍至新页";
                }
                GridInkCanvasSelectionCover.Visibility = Visibility.Visible;
                StrokesSelectionClone = new StrokeCollection();
                ImagesSelectionClone = new List<Image>();
            }
        }
    }
}
