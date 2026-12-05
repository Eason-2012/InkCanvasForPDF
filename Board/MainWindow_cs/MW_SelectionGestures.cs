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

            if (DrawingAttributesHistory.Count > 0)
            {
                timeMachine.CommitStrokeDrawingAttributesHistory(DrawingAttributesHistory);
                DrawingAttributesHistory = new Dictionary<Stroke, Tuple<DrawingAttributes, DrawingAttributes>>();
                foreach (var item in DrawingAttributesHistoryFlag)
                {
                    item.Value.Clear();
                }
            }

            if (selectedImages.Count > 0)
                MarkBoardImagesDirty();   // 图片旋转/翻转/缩放后标记存档
        }

        private void ApplyImageMatrixTransform(Image image, Matrix matrix, Point center, double transX = 0, double transY = 0)
        {
            // handle Translate:
            InkCanvas.SetLeft(image, InkCanvas.GetLeft(image) + transX);
            InkCanvas.SetTop(image, InkCanvas.GetTop(image) + transY);
            // handle Rotate and Scale:
            TransformGroup transformGroup = GetOrCreateTransformGroup(image);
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

        private TransformGroup GetOrCreateTransformGroup(Image image)
        {
            TransformGroup? transformGroup = image.RenderTransform as TransformGroup;
            if (transformGroup == null)
            {
                transformGroup = new TransformGroup();
                image.RenderTransform = transformGroup;
            }
            return transformGroup;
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

        private void GridInkCanvasSelectionCover_MouseDown(object sender, MouseButtonEventArgs e)
        {
            lastMousePoint = e.GetPosition(inkCanvas);
            isGridInkCanvasSelectionCoverMouseDown = true;
            if (isStrokeSelectionCloneOn)
            {
                StrokeCollection strokes = inkCanvas.GetSelectedStrokes();
                List<Image> imageList = InkCanvasImageHelper.GetSelectedImages(inkCanvas);
                isProgramChangeStrokeSelection = true;
                ImagesSelectionClone = InkCanvasImageHelper.CloneSelectedImages(inkCanvas);
                inkCanvas.Select(new StrokeCollection());
                StrokesSelectionClone = strokes.Clone();
                inkCanvas.Strokes.Add(StrokesSelectionClone);
                inkCanvas.Select(strokes, imageList);
                isProgramChangeStrokeSelection = false;
                if (imageList.Count > 0) MarkBoardImagesDirty();   // 克隆产生的图片需要存档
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
            if (isGridInkCanvasSelectionCoverMouseDown == false) return;
            Point mousePoint = e.GetPosition(inkCanvas);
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
        }

        private void GridInkCanvasSelectionCover_ManipulationStarting(object sender, ManipulationStartingEventArgs e)
        {
            e.Mode = ManipulationModes.All;
        }

        private void GridInkCanvasSelectionCover_ManipulationCompleted(object sender, ManipulationCompletedEventArgs e)
        {
            if (StrokeManipulationHistory?.Count > 0)
            {
                timeMachine.CommitStrokeManipulationHistory(StrokeManipulationHistory);
                foreach (var item in StrokeManipulationHistory)
                {
                    StrokeInitialHistory[item.Key] = item.Value.Item2;
                }
                StrokeManipulationHistory = null;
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

        StrokeCollection StrokesSelectionClone = new StrokeCollection();
        List<Image> ImagesSelectionClone = new List<Image>();

        private void GridInkCanvasSelectionCover_ManipulationDelta(object sender, ManipulationDeltaEventArgs e)
        {
            try
            {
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

                if (isStrokeSelectionCloneOn)
                {
                    StrokeCollection strokes = inkCanvas.GetSelectedStrokes();
                    List<Image> imageList = InkCanvasImageHelper.GetSelectedImages(inkCanvas);
                    isProgramChangeStrokeSelection = true;
                    ImagesSelectionClone = InkCanvasImageHelper.CloneSelectedImages(inkCanvas);
                    inkCanvas.Select(new StrokeCollection());
                    StrokesSelectionClone = strokes.Clone();
                    inkCanvas.Strokes.Add(StrokesSelectionClone);
                    inkCanvas.Select(strokes, imageList);
                    isProgramChangeStrokeSelection = false;
                }
            }
        }

        private void GridInkCanvasSelectionCover_PreviewTouchUp(object sender, TouchEventArgs e)
        {
            dec.Remove(e.TouchDevice.Id);
            if (dec.Count >= 1) return;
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
