using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace InkCanvasForPDF.Services;

/// <summary>触控无光标：只按 WPF 解析出的最终光标判定——默认箭头（null / Arrow）与手形（Hand）
/// 替换为空白光标（Cursors.None），其余光标（自定义笔尖 / 黑板擦 / 系统钢笔 / 十字等）保持。
/// 调试阶段：不区分触控与鼠标来源，鼠标同样替换。
/// 用进程级 UIElement 类处理器挂 Mouse.QueryCursor 冒泡事件（覆盖主窗口、Popup 浮层、独立窗口等一切元素）；
/// 标题栏等 WindowChrome 非客户区（HTCAPTION）不触发 QueryCursor，由窗口消息钩子 WM_SETCURSOR 补空白光标。</summary>
internal sealed class TouchCursorHider : IDisposable
{
    private const int WM_SETCURSOR = 0x0020;
    private const int HTCAPTION = 2;

    private static TouchCursorHider? s_current;
    private static bool s_classHandlerRegistered;

    private readonly Window _window;
    private readonly HwndSourceHook _msgHook;
    private HwndSource? _source;
    private bool _disposed;

    public TouchCursorHider(Window window)
    {
        _window = window;
        _msgHook = WndProc;
        if (!s_classHandlerRegistered)
        {
            s_classHandlerRegistered = true;
            EventManager.RegisterClassHandler(typeof(UIElement), Mouse.QueryCursorEvent,
                new QueryCursorEventHandler(OnAnyQueryCursor), true);
        }
        s_current = this;
        // WindowChrome 标题栏非客户区需要窗口消息钩子；句柄就绪后挂载
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
            AttachMessageHook();
        else
            window.SourceInitialized += OnSourceInitialized;
    }

    /// <summary>全局光标查询：未按模式判定，只看最终光标本身；不改 Handled，让父级仍按 WPF 原规则覆盖。</summary>
    private static void OnAnyQueryCursor(object sender, QueryCursorEventArgs e)
    {
        if (s_current == null || s_current._disposed)
            return;
        if (e.Cursor == null || ReferenceEquals(e.Cursor, Cursors.Arrow) || ReferenceEquals(e.Cursor, Cursors.Hand))
            e.Cursor = Cursors.None;
    }

    private void OnSourceInitialized(object? sender, EventArgs e) => AttachMessageHook();

    private void AttachMessageHook()
    {
        _window.SourceInitialized -= OnSourceInitialized;
        if (_source != null)
            return;
        var hwnd = new WindowInteropHelper(_window).Handle;
        if (hwnd == IntPtr.Zero)
            return;
        _source = HwndSource.FromHwnd(hwnd);
        _source?.AddHook(_msgHook);
    }

    /// <summary>标题栏（WindowChrome 非客户区 HTCAPTION）：系统直接设箭头、不走 QueryCursor；
    /// 此处置空光标（SetCursor(NULL) = 隐藏）并截断消息，防后续再设回箭头。客户区 HTCLIENT 不拦截。</summary>
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_SETCURSOR && (wParam.ToInt64() & 0xFFFF) == HTCAPTION)
        {
            SetCursor(IntPtr.Zero);
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (ReferenceEquals(s_current, this))
            s_current = null;
        _window.SourceInitialized -= OnSourceInitialized;
        _source?.RemoveHook(_msgHook);
        _source = null;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);
}
