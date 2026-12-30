using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace InkCanvasForPDF.Board.Helpers
{
    public static class InkCanvasImageHelper
    {
        public static bool IsNotCanvasElementSelected(InkCanvas inkCanvas)
        {
            if (inkCanvas.GetSelectedStrokes().Count > 0) return false;
            foreach (UIElement element in inkCanvas.GetSelectedElements())
            {
                if (element is Image selectedImage)
                {
                    return false;
                }
            }
            return true;
        }

        public static List<Image> GetSelectedImages(InkCanvas inkCanvas)
        {
            List<Image> selectedImages = new List<Image>();
            foreach (UIElement element in inkCanvas.GetSelectedElements())
            {
                if (element is Image selectedImage)
                {
                    selectedImages.Add(selectedImage);
                }
            }
            return selectedImages;
        }

        private static Image CloneImage(Image originalImage)
        {
            Image clonedImage = new Image
            {
                Source = originalImage.Source,
                Width = originalImage.Width,
                Height = originalImage.Height,
                Stretch = originalImage.Stretch,
                Opacity = originalImage.Opacity,
                RenderTransform = originalImage.RenderTransform?.Clone()
            };
            return clonedImage;
        }

        public static List<Image> CloneSelectedImages(InkCanvas inkCanvas)
        {
            List<Image> clonedImages = new List<Image>();
            foreach (UIElement element in inkCanvas.GetSelectedElements())
            {
                if (element is Image originalImage)
                {
                    Image clonedImage = CloneImage(originalImage);
                    InkCanvas.SetLeft(clonedImage, InkCanvas.GetLeft(originalImage));
                    InkCanvas.SetTop(clonedImage, InkCanvas.GetTop(originalImage));
                    inkCanvas.Children.Add(clonedImage);
                    clonedImages.Add(clonedImage);
                }
            }
            return clonedImages;
        }

        // ═══ 图片撤销快照 / TransformGroup 兼容（PDF 与画板共用）═══

        /// <summary>采集图片变换快照：InkCanvas.Left/Top + RenderTransform 矩阵。</summary>
        public static ImageTransformSnapshot CaptureImageSnapshot(Image image)
        {
            double left = InkCanvas.GetLeft(image);
            double top = InkCanvas.GetTop(image);
            return new ImageTransformSnapshot
            {
                Left = double.IsNaN(left) ? 0 : left,
                Top = double.IsNaN(top) ? 0 : top,
                RenderTransform = image.RenderTransform is Transform transform ? transform.Value : Matrix.Identity
            };
        }

        /// <summary>两个快照是否一致（6 分量逐一容差比较）。</summary>
        public static bool ImageSnapshotsEqual(ImageTransformSnapshot a, ImageTransformSnapshot b)
        {
            const double eps = 1e-6;
            return Math.Abs(a.Left - b.Left) < eps
                && Math.Abs(a.Top - b.Top) < eps
                && Math.Abs(a.RenderTransform.M11 - b.RenderTransform.M11) < eps
                && Math.Abs(a.RenderTransform.M12 - b.RenderTransform.M12) < eps
                && Math.Abs(a.RenderTransform.M21 - b.RenderTransform.M21) < eps
                && Math.Abs(a.RenderTransform.M22 - b.RenderTransform.M22) < eps
                && Math.Abs(a.RenderTransform.OffsetX - b.RenderTransform.OffsetX) < eps
                && Math.Abs(a.RenderTransform.OffsetY - b.RenderTransform.OffsetY) < eps;
        }

        /// <summary>还原图片快照：Left/Top + RenderTransform（统一用 TransformGroup 包单个 MatrixTransform，兼容后续追加变换）。</summary>
        public static void ApplyImageSnapshot(Image image, ImageTransformSnapshot snapshot)
        {
            InkCanvas.SetLeft(image, snapshot.Left);
            InkCanvas.SetTop(image, snapshot.Top);
            if (snapshot.RenderTransform.IsIdentity)
            {
                image.RenderTransform = null;
                return;
            }
            var group = new TransformGroup();
            group.Children.Add(new MatrixTransform(snapshot.RenderTransform));
            image.RenderTransform = group;
        }

        /// <summary>取/建 TransformGroup；原 RenderTransform 非 TransformGroup（例如反序列化得到的 MatrixTransform）时
        /// 作为第一个 child 保留，不能直接丢弃。</summary>
        public static TransformGroup GetOrCreateTransformGroup(Image image)
        {
            if (image.RenderTransform is TransformGroup group)
                return group;
            var newGroup = new TransformGroup();
            if (image.RenderTransform != null)
            {
                Transform existing = image.RenderTransform;
                image.RenderTransform = null;
                newGroup.Children.Add(existing);
            }
            image.RenderTransform = newGroup;
            return newGroup;
        }
    }
}
