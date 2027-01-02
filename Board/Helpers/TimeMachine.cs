#nullable disable warnings

using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using InkCanvasForPDF.Services;

namespace InkCanvasForPDF.Board.Helpers
{
    public class TimeMachine
    {
        private readonly List<TimeMachineHistory> _currentStrokeHistory = new List<TimeMachineHistory>();

        private int _currentIndex = -1;

        public delegate void OnUndoStateChange(bool status);

        public event OnUndoStateChange OnUndoStateChanged;

        public delegate void OnRedoStateChange(bool status);

        public event OnRedoStateChange OnRedoStateChanged;

        public void CommitStrokeUserInputHistory(StrokeCollection stroke, StrokeCollection? targetStrokes = null)
    {
        if (_currentIndex + 1 < _currentStrokeHistory.Count)
        {
            _currentStrokeHistory.RemoveRange(_currentIndex + 1, (_currentStrokeHistory.Count - 1) - _currentIndex);
        }
        var history = new TimeMachineHistory(stroke, TimeMachineHistoryType.UserInput, false)
        {
            TargetStrokes = targetStrokes
        };
        _currentStrokeHistory.Add(history);
        _currentIndex = _currentStrokeHistory.Count - 1;
        NotifyUndoRedoState();
    }

        public void CommitStrokeShapeHistory(StrokeCollection strokeToBeReplaced, StrokeCollection generatedStroke, StrokeCollection? targetStrokes = null)
        {
            if (_currentIndex + 1 < _currentStrokeHistory.Count)
            {
                _currentStrokeHistory.RemoveRange(_currentIndex + 1, (_currentStrokeHistory.Count - 1) - _currentIndex);
            }
            _currentStrokeHistory.Add(new TimeMachineHistory(generatedStroke,
                TimeMachineHistoryType.ShapeRecognition,
                false,
                strokeToBeReplaced)
            {
                TargetStrokes = targetStrokes
            });
            _currentIndex = _currentStrokeHistory.Count - 1;
            NotifyUndoRedoState();
        }

        public void CommitStrokeManipulationHistory(Dictionary<Stroke, Tuple<StylusPointCollection, StylusPointCollection>> stylusPointDictionary)
        {
            if (_currentIndex + 1 < _currentStrokeHistory.Count)
            {
                _currentStrokeHistory.RemoveRange(_currentIndex + 1, (_currentStrokeHistory.Count - 1) - _currentIndex);
            }
            _currentStrokeHistory.Add(
                new TimeMachineHistory(stylusPointDictionary,
                    TimeMachineHistoryType.Manipulation));
            _currentIndex = _currentStrokeHistory.Count - 1;
            NotifyUndoRedoState();
        }

        public void CommitStrokeDrawingAttributesHistory(Dictionary<Stroke, Tuple<DrawingAttributes, DrawingAttributes>> drawingAttributes)
        {
            if (_currentIndex + 1 < _currentStrokeHistory.Count)
            {
                _currentStrokeHistory.RemoveRange(_currentIndex + 1, (_currentStrokeHistory.Count - 1) - _currentIndex);
            }
            _currentStrokeHistory.Add(
                new TimeMachineHistory(drawingAttributes,
                    TimeMachineHistoryType.DrawingAttributes));
            _currentIndex = _currentStrokeHistory.Count - 1;
            NotifyUndoRedoState();
        }

        public void CommitStrokeEraseHistory(StrokeCollection stroke, StrokeCollection? sourceStroke = null, StrokeCollection? targetStrokes = null)
    {
        if (_currentIndex + 1 < _currentStrokeHistory.Count)
        {
            _currentStrokeHistory.RemoveRange(_currentIndex + 1, (_currentStrokeHistory.Count - 1) - _currentIndex);
        }
        var history = new TimeMachineHistory(stroke, TimeMachineHistoryType.Clear, true, sourceStroke)
        {
            TargetStrokes = targetStrokes
        };
        _currentStrokeHistory.Add(history);
        _currentIndex = _currentStrokeHistory.Count - 1;
        NotifyUndoRedoState();
    }

        public void CommitImageInsertHistory(UIElement image) => CommitImagesAddedHistory(new[] { image });

        /// <summary>图片新增（插入/克隆）：ImageInsert 条目，初始 StrokeHasBeenCleared=false → 撤销移除、重做加回。</summary>
        public void CommitImagesAddedHistory(IEnumerable<UIElement> images)
        {
            List<UIElement> list = ToImageList(images);
            if (list.Count == 0) return;
            TrimRedo();
            _currentStrokeHistory.Add(new TimeMachineHistory(list, TimeMachineHistoryType.ImageInsert, false));
            _currentIndex = _currentStrokeHistory.Count - 1;
            NotifyUndoRedoState();
        }

        /// <summary>图片被删：ImageInsert 条目，初始 StrokeHasBeenCleared=true → 撤销加回、重做再移除。</summary>
        public void CommitImagesRemovedHistory(IEnumerable<UIElement> images)
        {
            List<UIElement> list = ToImageList(images);
            if (list.Count == 0) return;
            TrimRedo();
            _currentStrokeHistory.Add(new TimeMachineHistory(list, TimeMachineHistoryType.ImageInsert, true));
            _currentIndex = _currentStrokeHistory.Count - 1;
            NotifyUndoRedoState();
        }

        /// <summary>选区变换一次手势一条：同条目同时携带点集 / 粗细 / 图片快照（任一可 null/空）。</summary>
        public void CommitSelectionTransformHistory(
            Dictionary<Stroke, Tuple<StylusPointCollection, StylusPointCollection>>? stylusPointDictionary,
            Dictionary<Stroke, Tuple<DrawingAttributes, DrawingAttributes>>? drawingAttributes,
            Dictionary<UIElement, Tuple<ImageTransformSnapshot, ImageTransformSnapshot>>? imageTransforms)
        {
            bool hasPoints = stylusPointDictionary != null && stylusPointDictionary.Count > 0;
            bool hasAttributes = drawingAttributes != null && drawingAttributes.Count > 0;
            bool hasImages = imageTransforms != null && imageTransforms.Count > 0;
            if (!hasPoints && !hasAttributes && !hasImages) return;
            TrimRedo();
            TimeMachineHistory history = new TimeMachineHistory(
                hasPoints ? stylusPointDictionary! : new Dictionary<Stroke, Tuple<StylusPointCollection, StylusPointCollection>>(),
                TimeMachineHistoryType.Manipulation);
            if (hasAttributes) history.DrawingAttributes = drawingAttributes!;
            if (hasImages) history.ImageTransforms = imageTransforms!;
            _currentStrokeHistory.Add(history);
            _currentIndex = _currentStrokeHistory.Count - 1;
            NotifyUndoRedoState();
        }

        /// <summary>克隆选择复制（笔画+图片合并一条 UserInput）：CurrentStroke=克隆笔画、ImageElements=克隆图片。</summary>
        public void CommitSelectionCloneHistory(StrokeCollection clonedStrokes, IEnumerable<UIElement> clonedImages, StrokeCollection? targetStrokes = null)
        {
            List<UIElement> imageList = ToImageList(clonedImages);
            bool hasStrokes = clonedStrokes != null && clonedStrokes.Count > 0;
            if (!hasStrokes && imageList.Count == 0) return;
            TrimRedo();
            var history = new TimeMachineHistory(clonedStrokes ?? new StrokeCollection(), TimeMachineHistoryType.UserInput, false)
            {
                TargetStrokes = targetStrokes
            };
            if (imageList.Count > 0) history.ImageElements = imageList;
            _currentStrokeHistory.Add(history);
            _currentIndex = _currentStrokeHistory.Count - 1;
            NotifyUndoRedoState();
        }

        /// <summary>激光笔迹淡出消失时入栈（同一批一起消失的多笔合并为一条）：初始 StrokeHasBeenCleared=true（已消失）
        /// → 撤销=重新显示这一组（重新 1s+1s 淡出）、重做=立即移除。</summary>
        public void CommitLaserStrokesVanishedHistory(List<LaserStrokeSnapshot> snapshots, StrokeCollection? targetStrokes = null)
        {
            if (snapshots == null || snapshots.Count == 0) return;
            TrimRedo();
            _currentStrokeHistory.Add(new TimeMachineHistory(snapshots, targetStrokes));
            _currentIndex = _currentStrokeHistory.Count - 1;
            NotifyUndoRedoState();
        }

        /// <summary>删除选中（笔画+图片合并一条 Clear，初始 StrokeHasBeenCleared=true）：CurrentStroke=被删笔画、ImageElements=被删图片。</summary>
        public void CommitSelectionDeleteHistory(StrokeCollection removedStrokes, IEnumerable<UIElement> removedImages, StrokeCollection? targetStrokes = null)
        {
            List<UIElement> imageList = ToImageList(removedImages);
            bool hasStrokes = removedStrokes != null && removedStrokes.Count > 0;
            if (!hasStrokes && imageList.Count == 0) return;
            TrimRedo();
            var history = new TimeMachineHistory(removedStrokes ?? new StrokeCollection(), TimeMachineHistoryType.Clear, true, null)
            {
                TargetStrokes = targetStrokes
            };
            if (imageList.Count > 0) history.ImageElements = imageList;
            _currentStrokeHistory.Add(history);
            _currentIndex = _currentStrokeHistory.Count - 1;
            NotifyUndoRedoState();
        }

        /// <summary>剥离全部历史条目的图片载荷（画板切页/退出画板导出前调用：图片按槽位字节重建，旧 Image 实例失效）；
        /// 纯图片条目删除并修正索引。</summary>
        public void StripImagePayloads()
        {
            if (_currentStrokeHistory.Count == 0) return;
            bool changed = false;
            var kept = new List<TimeMachineHistory>();
            int newIndex = -1;
            for (int i = 0; i < _currentStrokeHistory.Count; i++)
            {
                TimeMachineHistory item = _currentStrokeHistory[i];
                bool hadImage = item.ImageTransforms != null || (item.ImageElements != null && item.ImageElements.Count > 0);
                if (hadImage)
                {
                    changed = true;
                    item.ImageTransforms = null;
                    item.ImageElements = null;
                }
                if (hadImage && IsEmptyImageAwareHistory(item)) continue;
                kept.Add(item);
                if (i <= _currentIndex) newIndex = kept.Count - 1;
            }
            if (!changed) return;
            _currentStrokeHistory.Clear();
            _currentStrokeHistory.AddRange(kept);
            _currentIndex = newIndex;
            NotifyUndoRedoState();
        }

        private static List<UIElement> ToImageList(IEnumerable<UIElement>? images)
        {
            var list = new List<UIElement>();
            if (images == null) return list;
            foreach (UIElement element in images)
            {
                if (element != null) list.Add(element);
            }
            return list;
        }

        private static bool IsEmptyImageAwareHistory(TimeMachineHistory item)
        {
            switch (item.CommitType)
            {
                case TimeMachineHistoryType.Manipulation:
                    return (item.StylusPointDictionary == null || item.StylusPointDictionary.Count == 0)
                        && (item.DrawingAttributes == null || item.DrawingAttributes.Count == 0);
                case TimeMachineHistoryType.DrawingAttributes:
                    return item.DrawingAttributes == null || item.DrawingAttributes.Count == 0;
                case TimeMachineHistoryType.UserInput:
                case TimeMachineHistoryType.ShapeRecognition:
                case TimeMachineHistoryType.Clear:
                    return (item.CurrentStroke == null || item.CurrentStroke.Count == 0)
                        && (item.ReplacedStroke == null || item.ReplacedStroke.Count == 0);
                case TimeMachineHistoryType.ImageInsert:
                    return true;
                case TimeMachineHistoryType.Laser:
                    return false;
                default:
                    return false;
            }
        }

        private void TrimRedo()
        {
            if (_currentIndex + 1 < _currentStrokeHistory.Count)
            {
                _currentStrokeHistory.RemoveRange(_currentIndex + 1, (_currentStrokeHistory.Count - 1) - _currentIndex);
            }
        }

        public void ClearStrokeHistory()
        {
            _currentStrokeHistory.Clear();
            _currentIndex = -1;
            NotifyUndoRedoState();
        }

        public TimeMachineHistory Undo()
        {
            var item = _currentStrokeHistory[_currentIndex];
            item.StrokeHasBeenCleared = !item.StrokeHasBeenCleared;
            _currentIndex--;
            NotifyUndoRedoState();
            return item;
        }

        public TimeMachineHistory Redo()
        {
            var item = _currentStrokeHistory[++_currentIndex];
            item.StrokeHasBeenCleared = !item.StrokeHasBeenCleared;
            NotifyUndoRedoState();
            return item;
        }

        public TimeMachineHistory[] ExportTimeMachineHistory()
        {
            if (_currentIndex + 1 < _currentStrokeHistory.Count)
            {
                _currentStrokeHistory.RemoveRange(_currentIndex + 1, (_currentStrokeHistory.Count - 1) - _currentIndex);
            }
            return _currentStrokeHistory.ToArray();
        }

        public bool ImportTimeMachineHistory(TimeMachineHistory[] sourceHistory)
        {
            _currentStrokeHistory.Clear();
            _currentStrokeHistory.AddRange(sourceHistory);
            _currentIndex = _currentStrokeHistory.Count - 1;
            NotifyUndoRedoState();
            return true;
        }

        private void NotifyUndoRedoState()
        {
            OnUndoStateChanged?.Invoke(_currentIndex > -1);
            OnRedoStateChanged?.Invoke(_currentIndex < _currentStrokeHistory.Count - 1);
        }
    }

    public class TimeMachineHistory
    {
        public TimeMachineHistoryType CommitType;
        public bool StrokeHasBeenCleared = false;
        public StrokeCollection CurrentStroke;
        public StrokeCollection? ReplacedStroke;
        /// <summary>该条目发生所在的笔画集合（PDF 多页直改目标；画板单画布不使用，null=回退到画板 inkCanvas.Strokes）。</summary>
        public StrokeCollection? TargetStrokes;
        public List<UIElement>? ImageElements;
        /// <summary>图片变换快照：Value1=手势前、Value2=手势后（Manipulation 条目使用）。</summary>
        public Dictionary<UIElement, Tuple<ImageTransformSnapshot, ImageTransformSnapshot>>? ImageTransforms;
        //这里说一下 Tuple 的 Value1 是初始值 ; Value 2 是改变值
        public Dictionary<Stroke, Tuple<StylusPointCollection, StylusPointCollection>> StylusPointDictionary;
        public Dictionary<Stroke, Tuple<DrawingAttributes, DrawingAttributes>> DrawingAttributes;
        /// <summary>激光笔迹快照组（CommitType=Laser 使用；同一批淡出消失的多笔合并一条；无干墨、不进持久化）。</summary>
        public List<LaserStrokeSnapshot>? LaserStrokes;
        // Laser（激光笔迹消失批次）：无干墨，仅快照组 + 可选目标笔画集合；初始 StrokeHasBeenCleared=true（已消失）
        public TimeMachineHistory(List<LaserStrokeSnapshot> snapshots, StrokeCollection? targetStrokes)
        {
            CommitType = TimeMachineHistoryType.Laser;
            StrokeHasBeenCleared = true;
            CurrentStroke = new StrokeCollection();
            LaserStrokes = snapshots;
            TargetStrokes = targetStrokes;
        }
        // UserInput
        public TimeMachineHistory(StrokeCollection currentStroke, TimeMachineHistoryType commitType, bool strokeHasBeenCleared)
        {
            CommitType = commitType;
            CurrentStroke = currentStroke;
            StrokeHasBeenCleared = strokeHasBeenCleared;
            ReplacedStroke = null;
        }
        // Clear
        public TimeMachineHistory(StrokeCollection currentStroke, TimeMachineHistoryType commitType, bool strokeHasBeenCleared, StrokeCollection? replacedStroke)
        {
            CommitType = commitType;
            CurrentStroke = currentStroke;
            StrokeHasBeenCleared = strokeHasBeenCleared;
            ReplacedStroke = replacedStroke;
        }
        // StrokeManipulation
        public TimeMachineHistory(Dictionary<Stroke, Tuple<StylusPointCollection, StylusPointCollection>> stylusPointDictionary, TimeMachineHistoryType commitType)
        {
            CommitType = commitType;
            StylusPointDictionary = stylusPointDictionary;
        }
        // trokeDrawingAttributes
        public TimeMachineHistory(Dictionary<Stroke, Tuple<DrawingAttributes, DrawingAttributes>> drawingAttributes, TimeMachineHistoryType commitType)
        {
            CommitType = commitType;
            DrawingAttributes = drawingAttributes;
        }
        // Image 增删
        public TimeMachineHistory(UIElement imageElement, TimeMachineHistoryType commitType, bool strokeHasBeenCleared)
            : this(new[] { imageElement }, commitType, strokeHasBeenCleared)
        {
        }

        public TimeMachineHistory(IEnumerable<UIElement> imageElements, TimeMachineHistoryType commitType, bool strokeHasBeenCleared)
        {
            CommitType = commitType;
            ImageElements = new List<UIElement>(imageElements);
            StrokeHasBeenCleared = strokeHasBeenCleared;
        }
    }

    /// <summary>图片变换快照：Left/Top 位置 + RenderTransform 矩阵（无变换 = Matrix.Identity）。</summary>
    public class ImageTransformSnapshot
    {
        public double Left { get; set; }
        public double Top { get; set; }
        public Matrix RenderTransform { get; set; } = Matrix.Identity;
    }

    public enum TimeMachineHistoryType
    {
        UserInput,
        ShapeRecognition,
        Clear,
        Manipulation,
        DrawingAttributes,
        ImageInsert,
        Laser
    }
}