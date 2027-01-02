using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;

namespace InkCanvasForPDF.Services;

/// <summary>会话统一单调时钟（秒）。</summary>
public static class SmartEraserClock
{
    private static readonly Stopwatch _watch = Stopwatch.StartNew();
    public static double NowSeconds => _watch.Elapsed.TotalSeconds;
}

/// <summary>一次智能擦指针会话：把 SpeedEraserController 的直径变化落实到指定画布的 StrokeCollection.Erase。
/// 画布坐标与屏幕 DIP 之间按 DisplayScale 换算（页内形状宽 = 直径 / DisplayScale，38:56 黑板擦矩形）。</summary>
public sealed class SmartEraserSession
{
    private const double MinEraseDistanceScreenDip = 0.5;

    private readonly SpeedEraserController _controller = new();
    private readonly InkCanvas _canvas;
    private readonly double _displayScale;
    private Point _lastPoint;
    private double _diameterDip = 32.0;
    private bool _ended;

    public InkCanvas Canvas => _canvas;
    public double DiameterDip => _diameterDip;
    public double Speed => _controller.Speed;

    public SmartEraserSession(InkCanvas canvas, double displayScale)
    {
        _canvas = canvas;
        _displayScale = double.IsFinite(displayScale) && displayScale > 0.01 ? displayScale : 1.0;
    }

    /// <summary>开始会话：在起点立即擦一下，返回初始直径（DIP）。</summary>
    public double Start(Point canvasPoint, double nowSeconds, double baseDiameterDip, int sensitivity)
    {
        _ended = false;
        _controller.Reset(canvasPoint.X * _displayScale, canvasPoint.Y * _displayScale, nowSeconds, baseDiameterDip, sensitivity);
        _lastPoint = canvasPoint;
        _diameterDip = _controller.DiameterDip;
        EraseSegment(canvasPoint, canvasPoint, _diameterDip);
        return _diameterDip;
    }

    /// <summary>输入移动：更新速度/直径并按当前直径擦除上一位置到新位置之间的整段，返回当前直径（DIP）。</summary>
    public double Move(Point canvasPoint, double nowSeconds)
    {
        if (_ended)
            return _diameterDip;
        _diameterDip = _controller.Update(canvasPoint.X * _displayScale, canvasPoint.Y * _displayScale, nowSeconds);
        double dx = canvasPoint.X - _lastPoint.X;
        double dy = canvasPoint.Y - _lastPoint.Y;
        double distScreen = Math.Sqrt(dx * dx + dy * dy) * _displayScale;
        if (distScreen >= MinEraseDistanceScreenDip)
        {
            EraseSegment(_lastPoint, canvasPoint, _diameterDip);
            _lastPoint = canvasPoint;
        }
        return _diameterDip;
    }

    /// <summary>定时器推进（无新输入）：速度衰减、精细/空闲缩小；不产生擦除。</summary>
    public double Advance(double nowSeconds)
    {
        if (_ended)
            return _diameterDip;
        _diameterDip = _controller.Advance(nowSeconds);
        return _diameterDip;
    }

    public void End()
    {
        _ended = true;
    }

    private void EraseSegment(Point a, Point b, double diameterDip)
    {
        if (_canvas.Strokes.Count == 0)
            return;
        double widthPage = Math.Max(1.0, diameterDip / _displayScale);
        var shape = new RectangleStylusShape(widthPage, InkCircleCursor.EraserBoardHeight(widthPage));
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        int steps = Math.Max(1, (int)Math.Ceiling(dist / Math.Max(1.0, widthPage / 3.0)));
        var points = new List<Point>(steps);
        if (dist <= 0.0001)
        {
            points.Add(a);
        }
        else
        {
            for (int i = 1; i <= steps; i++)
                points.Add(new Point(a.X + dx * i / steps, a.Y + dy * i / steps));
        }
        try { _canvas.Strokes.Erase(points, shape); }
        catch { }   // 集合在途变化（翻页/撤销等）不阻断主流程
    }
}
