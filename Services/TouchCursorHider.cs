using System;
using System.Windows;
using System.Windows.Input;

namespace InkCanvasForPDF.Services;

/// <summary>触控无光标：把实际要显示的光标中的默认箭头（null / Arrow）与手形（Hand）替换为空白光标
/// （Cursors.None，系统内置不可见光标，不会像自绘全透明位图那样显示成黑块）；其余光标
/// （自定义笔尖 / 黑板擦 / 系统钢笔等）原样保持。判定只看 WPF 解析出的最终光标本身，不按工具/编辑模式判定。
/// 调试阶段：不区分触控与鼠标来源，鼠标同样替换为空白光标。
/// 挂在窗口的 Mouse.QueryCursor 冒泡路由事件上，等元素 class handler 处理完后再决定是否替换。</summary>
internal sealed class TouchCursorHider : IDisposable
{
    private readonly UIElement _root;
    private readonly QueryCursorEventHandler _handler;
    private bool _disposed;

    public TouchCursorHider(Window window)
    {
        _root = window;
        _handler = OnQueryCursor;
        _root.AddHandler(Mouse.QueryCursorEvent, _handler, true);
    }

    private void OnQueryCursor(object sender, QueryCursorEventArgs e)
    {
        if (e.Cursor == null || ReferenceEquals(e.Cursor, Cursors.Arrow) || ReferenceEquals(e.Cursor, Cursors.Hand))
            e.Cursor = Cursors.None;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _root.RemoveHandler(Mouse.QueryCursorEvent, _handler);
    }
}
