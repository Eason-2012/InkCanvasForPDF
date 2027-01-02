#nullable disable warnings

using InkCanvasForPDF.Board.Helpers;
using InkCanvasForPDF.ViewModels;
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Media;

namespace InkCanvasForPDF.Board
{
    public partial class BoardView
    {
        int inkColor = 1;

        // 墨迹菜单当前页签（0=硬笔 1=软笔 2=荧光笔 3=激光笔）；记忆值直接存 Settings.Canvas（LastPenKind/Pen*/Highlighter*/Laser*，硬/软笔共用 Pen*）
        int boardInkType = 0;

        /// <summary>滑块/不透明度回填重入守卫（程序化赋 Value 不写回设置）。</summary>
        private bool _syncingBoardInkControls;

        /// <summary>旧文档色号兼容：旧青 7 → 蓝 3；旧荧光笔 101~106 → 新色号（红/橙/黄/浅绿/蓝/粉）。</summary>
        private static int NormalizeBoardLegacyColor(int color) => color switch
        {
            7 => 3,
            101 => 1,
            102 => 8,
            103 => 4,
            104 => 11,
            105 => 3,
            106 => 6,
            _ => color,
        };

        private void InkWidthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _syncingBoardInkControls) return;
            Settings.Canvas.InkWidth = ((Slider)sender).Value / 2;
            SaveActiveWidthToStore();
            ApplyBoardInkDrawingAttributes();
            UpdateBoardWidthDots();
            RefreshBoardInkPreview();
            SaveSettingsToFile();
        }

        private void ColorSwitchCheck()
        {
            forceEraser = false;
            HideSubPanels("color");
            if (Main_Grid.Background == Brushes.Transparent)
            {
                if (currentMode == 1)
                {
                    currentMode = 0;
                    GridBackgroundCover.Visibility = Visibility.Collapsed;
                    AnimationsHelper.HideWithSlideAndFade(BlackboardLeftSide);
                    AnimationsHelper.HideWithSlideAndFade(BlackboardCenterSide);
                    AnimationsHelper.HideWithSlideAndFade(BlackboardRightSide);
                }
                BtnHideInkCanvas_Click(null, null);
            }

            StrokeCollection strokes = inkCanvas.GetSelectedStrokes();
            if (strokes.Count != 0)
            {
                foreach (Stroke stroke in strokes)
                {
                    try
                    {
                        stroke.DrawingAttributes.Color = inkCanvas.DefaultDrawingAttributes.Color;
                    }
                    catch { }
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
            else
            {
                inkCanvas.IsManipulationEnabled = true;
                drawingShapeMode = 0;
                inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
                CancelSingleFingerDragMode();
                forceEraser = false;
                CheckColorTheme();
            }

            isLongPressSelected = false;
        }

        /// <summary>按当前页签/颜色/粗细重建画板画笔属性（与 PDF 侧笔尖同源：毛笔斜椭圆、荧光笔竖矩形）。</summary>
        private void ApplyBoardInkDrawingAttributes()
        {
            if (drawingAttributes == null || !isLoaded) return;
            var color = BoardCurrentInkColor;
            if (boardInkType == 3)
            {
                // 激光笔：恒定宽度、圆头圆角、无压感无笔锋；粗细不除二（实际屏幕宽度 = 滑块值 = InkWidth×2）
                drawingAttributes.StylusTip = StylusTip.Ellipse;
                drawingAttributes.StylusTipTransform = Matrix.Identity;
                drawingAttributes.Color = color;
                drawingAttributes.Height = Settings.Canvas.InkWidth * 2;
                drawingAttributes.Width = Settings.Canvas.InkWidth * 2;
                drawingAttributes.IsHighlighter = false;
                drawingAttributes.IgnorePressure = true;
            }
            else if (boardInkType == 2)
            {
                drawingAttributes.StylusTipTransform = Matrix.Identity;   // 荧光笔永不斜置（原地改 DA，必须显式复位）
                drawingAttributes.Height = 30 + Settings.Canvas.InkWidth * 2;   // 对齐 ICA：实际宽 = 30 + 滑块值（滑块值 = InkWidth×2）
                if (_highlighterInkStyleEnabled)
                {
                    drawingAttributes.StylusTip = StylusTip.Rectangle;   // 荧光笔竖长方体笔尖（方角矩形，固定竖直不随笔迹旋转）
                    drawingAttributes.Width = drawingAttributes.Height / 8;   // 1:8 竖直矩形（对齐 UInk nib aspect 0.125）
                }
                else
                {
                    drawingAttributes.StylusTip = StylusTip.Ellipse;   // 关=圆形荧光笔
                    drawingAttributes.Width = drawingAttributes.Height;
                }
                drawingAttributes.Color = Color.FromArgb((byte)Math.Clamp(Settings.Canvas.InkAlpha, 20, 240), color.R, color.G, color.B);
                drawingAttributes.IsHighlighter = true;
                drawingAttributes.IgnorePressure = true;   // 荧光笔屏蔽压感（等粗绘制）
            }
            else
            {
                drawingAttributes.StylusTip = StylusTip.Ellipse;   // 切回画笔复位为 WPF 默认圆点笔尖
                if (_brushInkStyleEnabled)
                {
                    Matrix tip = Matrix.Identity;   // 必须从 Identity 起算（default 零矩阵会退化）
                    tip.Scale(InkToolViewModel.BrushTipSquash, 1.0);   // 横向压扁（与 PDF 侧笔尖共用常量）
                    tip.Rotate(InkToolViewModel.BrushTipAngleDeg);     // 斜置（先压扁后旋转）
                    drawingAttributes.StylusTipTransform = tip;
                }
                else
                    drawingAttributes.StylusTipTransform = Matrix.Identity;   // 关=普通圆点
                drawingAttributes.Color = color;
                drawingAttributes.Height = Settings.Canvas.InkWidth;
                drawingAttributes.Width = Settings.Canvas.InkWidth;
                drawingAttributes.IsHighlighter = false;
                drawingAttributes.IgnorePressure = false;  // 复位为 WPF 默认（跟随压感）
            }
            RefreshTimePressureArmed();   // 颜色/荧光笔档位切换影响时间笔锋武装状态（荧光笔豁免）
            ApplyInkCursor();   // 颜色/粗细/笔尖样式（含荧光笔页签、两个墨迹样式开关）变化即时刷新笔尖光标
        }

        /// <summary>刷新画布底色（白板/黑板）、画笔属性、色板勾标与预览。</summary>
        private void CheckColorTheme(bool changeColorTheme = false)
        {
            if (changeColorTheme)
            {
                if (currentMode != 0)
                {
                    if (Settings.Canvas.UsingWhiteboard)
                        GridBackgroundCover.Background = new SolidColorBrush(StringToColor("#FFF2F2F2"));
                    else
                        GridBackgroundCover.Background = new SolidColorBrush(StringToColor("#FF1F1F1F"));
                }
            }

            ApplyBoardInkDrawingAttributes();
            ApplyBoardPaletteColors();
            RefreshBoardInkPreview();
        }

        private void CheckLastColor(int color)
        {
            StrokeCollection strokes = inkCanvas.GetSelectedStrokes();
            if (strokes.Count > 0)
            {
                var baseColor = color == BoardCustomColorIndex
                    ? BoardCustomPenColor
                    : InkToolViewModel.PenColorMap.TryGetValue(color, out var c) ? c : Colors.Black;
                Color targetedColor = boardInkType == 2
                    ? Color.FromArgb((byte)Math.Clamp(Settings.Canvas.InkAlpha, 20, 240), baseColor.R, baseColor.G, baseColor.B)
                    : baseColor;
                foreach (Stroke stroke in strokes)
                {
                    try
                    {
                        stroke.DrawingAttributes.Color = targetedColor;
                    }
                    catch { }
                }
                // 选区改色立即入撤销（非选区分支由 ColorSwitchCheck 提交）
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
            else
            {
                inkColor = color;
                SaveActiveColorToStore(color);   // 按当前墨迹类型写入记忆色
                ColorSwitchCheck();
                SaveSettingsToFile();
            }
        }

        // ────────── 墨迹菜单页签（硬笔/软笔/荧光笔）与按类型记忆 ──────────

        /// <summary>把颜色写入当前墨迹类型的记忆存储（硬/软笔共用 PenColor）。</summary>
        private void SaveActiveColorToStore(int? color = null)
        {
            int c = color ?? inkColor;
            switch (boardInkType)
            {
                case 0:
                case 1: Settings.Canvas.PenColor = c; break;
                case 2: Settings.Canvas.HighlighterColor = c; break;
                case 3: Settings.Canvas.LaserColor = c; break;
            }
        }

        /// <summary>把当前粗细（InkWidth，滑块值一半）写入当前墨迹类型的记忆存储（硬/软笔共用 PenWidth）。</summary>
        private void SaveActiveWidthToStore()
        {
            switch (boardInkType)
            {
                case 0:
                case 1: Settings.Canvas.PenWidth = Settings.Canvas.InkWidth; break;
                case 2: Settings.Canvas.HighlighterWidth = Settings.Canvas.InkWidth; break;
                case 3: Settings.Canvas.LaserWidth = Settings.Canvas.InkWidth; break;
            }
        }

        /// <summary>切换画板墨迹类型（0=硬笔 1=软笔 2=荧光笔）：装入该类型记忆的粗细（硬/软笔共用）与记忆色
        /// （色号与 PDF 一致 0~11 固定色 + 12 自定义；旧文档色号先归一化）；硬/软笔记忆色非法或与画布同色不可见
        /// （白板存白 5、黑板存黑 0）时按画布兜底（白底深色红笔、黑底白笔），切页签不覆盖；荧光笔装入记忆色。
        /// 压感随硬/软笔切换（荧光笔保持上次值，其本身豁免时间笔锋武装）。调用方随后 CheckColorTheme 刷新 UI。</summary>
        private void ApplyBoardInkType(int type)
        {
            EndSmartEraser();   // 切墨迹类型：结束可能残留的智能擦会话
            ResetEraserVisualState();
            int oldType = boardInkType;
            boardInkType = Math.Clamp(type, 0, 3);
            switch (boardInkType)
            {
                case 0:
                case 1: Settings.Canvas.InkWidth = Math.Clamp(Settings.Canvas.PenWidth, 1, 15); break;
                case 2: Settings.Canvas.InkWidth = Math.Clamp(Settings.Canvas.HighlighterWidth, 1, 15); break;
                case 3: Settings.Canvas.InkWidth = Math.Clamp(Settings.Canvas.LaserWidth, 1, 15); break;
            }
            if (boardInkType == 2)
            {
                int hc = NormalizeBoardLegacyColor(Settings.Canvas.HighlighterColor);
                inkColor = hc < 0 || hc > BoardCustomColorIndex ? 4 : hc;
            }
            else if (boardInkType == 3)
            {
                int lc = NormalizeBoardLegacyColor(Settings.Canvas.LaserColor);
                bool invisible = lc < 0 || lc > BoardCustomColorIndex
                    || (Settings.Canvas.UsingWhiteboard && lc == 5)
                    || (!Settings.Canvas.UsingWhiteboard && lc == 0);
                inkColor = invisible
                    ? (Settings.Canvas.UsingWhiteboard ? 1 : 5)
                    : lc;
            }
            else
            {
                int stored = NormalizeBoardLegacyColor(Settings.Canvas.PenColor);
                bool invisible = stored < 0 || stored > BoardCustomColorIndex
                    || (Settings.Canvas.UsingWhiteboard && stored == 5)
                    || (!Settings.Canvas.UsingWhiteboard && stored == 0);
                inkColor = invisible
                    ? (Settings.Canvas.UsingWhiteboard ? 1 : 5)   // 白底深色红笔、黑底白笔兜底
                    : stored;                                     // 恢复记忆色（同 PDF）
            }
            if (boardInkType == 0) _pressureEnabled = false;
            else if (boardInkType == 1) _pressureEnabled = true;
            // 从激光笔切回普通笔：恢复原生收墨模式（激光模式下被强制为 None）
            if (oldType == 3 && boardInkType != 3 && !forceEraser && drawingShapeMode == 0 && !isInMultiTouchMode
                && inkCanvas.EditingMode == InkCanvasEditingMode.None)
                inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
            RefreshTimePressureArmed();
        }

        /// <summary>墨迹菜单页签切换：旧类型活动值回写记忆 → 装入新类型（LastPenKind 记含荧光笔）→
        /// 回填滑块/档位点/预览 → CheckColorTheme 刷新色板勾标与画笔属性 → 落盘。
        /// 不按画布覆盖颜色：硬/软笔共用 PenColor，切页签保留当前颜色（黑白换色只在进入画板/画布切换时发生）。</summary>
        private void BoardPivotInk_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!isLoaded) return;
            int target = BoardPivotInk.SelectedIndex;
            if (target < 0 || target == boardInkType) return;
            SaveActiveColorToStore();
            SaveActiveWidthToStore();
            ApplyBoardInkType(target);
            Settings.Canvas.LastPenKind = boardInkType;   // 记为上次启用页签（含荧光笔）
            SyncBoardInkControls();
            CheckColorTheme();
            SaveSettingsToFile();
        }

        /// <summary>把当前活动值回填到墨迹菜单控件（三页签粗细滑块、荧光笔不透明度、档位点、预览）。</summary>
        private void SyncBoardInkControls()
        {
            double sliderVal = Math.Clamp(Settings.Canvas.InkWidth * 2, 1, 30);
            _syncingBoardInkControls = true;
            BoardInkWidthSlider.Value = sliderVal;
            BoardInkWidthSliderSoft.Value = sliderVal;
            BoardInkHighlighterWidthSlider.Value = sliderVal;
            BoardInkWidthSliderLaser.Value = sliderVal;
            BoardInkAlphaSlider.Value = Math.Clamp(Settings.Canvas.InkAlpha, 20, 240);
            _syncingBoardInkControls = false;
            UpdateBoardWidthDots();
            RefreshBoardInkPreview();
        }

        /// <summary>荧光笔"粗细"滑块：写活动值与荧光笔记忆，重算画笔属性（30 + 滑块值）。</summary>
        private void InkHighlighterWidthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _syncingBoardInkControls) return;
            Settings.Canvas.InkWidth = ((Slider)sender).Value / 2;
            Settings.Canvas.HighlighterWidth = Settings.Canvas.InkWidth;
            ApplyBoardInkDrawingAttributes();
            UpdateBoardWidthDots();
            RefreshBoardInkPreview();
            SaveSettingsToFile();
        }

        private Color StringToColor(string colorStr)
        {
            Byte[] argb = new Byte[4];
            for (int i = 0; i < 4; i++)
            {
                char[] charArray = colorStr.Substring(i * 2 + 1, 2).ToCharArray();
                Byte b1 = toByte(charArray[0]);
                Byte b2 = toByte(charArray[1]);
                argb[i] = (Byte)(b2 | (b1 << 4));
            }
            return Color.FromArgb(argb[0], argb[1], argb[2], argb[3]);//#FFFFFFFF
        }

        private static byte toByte(char c)
        {
            byte b = (byte)"0123456789ABCDEF".IndexOf(c);
            return b;
        }
    }
}
