#nullable disable warnings

using System;
using System.Windows;
using System.Windows.Controls;

namespace InkCanvasForPDF.Board
{
    public partial class BoardView
    {
        /// <summary>荧光笔不透明度滑块：写 InkAlpha → 重算画笔属性（含 alpha）→ 刷新预览 → 落盘。</summary>
        private void InkAlphaSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _syncingBoardInkControls) return;
            Settings.Canvas.InkAlpha = (int)Math.Clamp(e.NewValue, 20, 240);
            ApplyBoardInkDrawingAttributes();
            RefreshBoardInkPreview();
            SaveSettingsToFile();
        }
    }
}
