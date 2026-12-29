using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace InkCanvasForPDF.Services;

/// <summary>触控无光标：只按 WPF 解析出的最终光标判定——默认箭头（null / Arrow）、手形（Hand）
/// 以及关闭"画笔光标"后的笔尖形状光标（圆点/矩形/斜椭圆，InkCircleCursor.LastPenTipCursor）
/// 替换为空白光标（Cursors.None），其余光标（黑板擦 / 系统钢笔 / 十字等）保持。
/// 仅触摸屏输入生效：最近一次输入为触摸/笔时替换，真实鼠标输入保持原光标。
/// 用进程级 UIElement 类处理器挂 Mouse.QueryCursor 冒泡事件（覆盖主窗口、Popup 浮层、独立窗口等一切元素）；
/// 标题栏等 WindowChrome 非客户区（HTCAPTION）不触发 QueryCursor，由窗口消息钩子 WM_SETCURSOR 补空白光标。</summary>
internal sealed class TouchCursorHider : IDisposable
{
    private const int WM_SETCURSOR = 0x0020;
    private const int HTCAPTION = 2;

    // 鼠标/非客户区鼠标消息范围（WM_NCMOUSEMOVE ~ WM_NCXBUTTONDBLCLK、WM_MOUSEMOVE ~ WM_MOUSEHWHEEL）
    private const int WM_NCMOUSEMOVE = 0x00A0;
    private const int WM_NCXBUTTONDBLCLK = 0x00AD;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_MOUSEHWHEEL = 0x020E;
    // 触摸/指针消息范围（WM_TOUCH ~ WM_POINTERHWHEEL，含非客户区 WM_NCPOINTER*）
    private const int WM_TOUCH = 0x0240;
    private const int WM_POINTERHWHEEL = 0x024F;

    private const long TouchMouseSignature = 0xFF515700;   // 触摸/笔提升注入鼠标消息的 GetMessageExtraInfo 签名（低 32 位）
    private const long SignatureMask = 0xFFFFFF00;

    private static TouchCursorHider? s_current;
    private static bool s_classHandlerRegistered;

    /// <summary>当前最近输入是否来自触摸屏/笔（供独立浮窗做局部光标接管时复用）。</summary>
    internal static bool IsTouchInput => s_current != null && !s_current._disposed && s_current._lastInputFromTouch;

    private readonly Window _window;
    private readonly HwndSourceHook _msgHook;
    private HwndSource? _source;
    private bool _lastInputFromTouch;   // 最近一次输入是否来自触摸屏/笔（false = 真实鼠标）
    private bool _captionCursorHidden;  // 标题栏（HTCAPTION）期间是否已用 OverrideCursor 压住光标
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
        // 消息进入 WPF 派发前判别输入来源：触摸提升的鼠标消息带签名（WM_MOUSEMOVE 等 + GetMessageExtraInfo），
        // 触摸/笔原生指针消息（WM_TOUCH / WM_POINTER*）无签名也直接判为触摸。
        ComponentDispatcher.ThreadPreprocessMessage += OnThreadPreprocessMessage;
        // WindowChrome 标题栏非客户区需要窗口消息钩子；句柄就绪后挂载
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
            AttachMessageHook();
        else
            window.SourceInitialized += OnSourceInitialized;
        window.Deactivated += OnWindowDeactivated;
    }

    /// <summary>泵出消息在 WPF 处理前更新输入来源：鼠标消息按签名判别（触摸提升 → true，真实鼠标 → false）；
    /// 触摸/指针消息直接判为触摸。保证随后 WPF 的 QueryCursor 已看到正确来源。</summary>
    private void OnThreadPreprocessMessage(ref MSG msg, ref bool handled)
    {
        int m = msg.message;
        if (m >= WM_NCMOUSEMOVE && m <= WM_NCXBUTTONDBLCLK ||
            m >= WM_MOUSEMOVE && m <= WM_MOUSEHWHEEL)
        {
            _lastInputFromTouch = IsTouchSignature(GetMessageExtraInfo());
        }
        else if (m >= WM_TOUCH && m <= WM_POINTERHWHEEL)
        {
            _lastInputFromTouch = true;
        }
    }

    private static bool IsTouchSignature(IntPtr extra)
    {
        long value = unchecked((long)extra.ToInt64());
        return (value & SignatureMask) == TouchMouseSignature;
    }

    /// <summary>全局光标查询：只在触摸输入时生效，只按最终光标本身判定（不按工具模式）；不改 Handled，让父级仍按 WPF 原规则覆盖。</summary>
    private static void OnAnyQueryCursor(object sender, QueryCursorEventArgs e)
    {
        if (s_current == null || s_current._disposed || !s_current._lastInputFromTouch)
            return;
        if (e.Cursor == null || ReferenceEquals(e.Cursor, Cursors.Arrow) || ReferenceEquals(e.Cursor, Cursors.Hand)
            || ReferenceEquals(e.Cursor, InkCircleCursor.LastPenTipCursor))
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
    /// 只按下表判定：WM_SETCURSOR 的命中测试码在 lParam 低字（HTCAPTION=2 / HTCLIENT=1），不在 wParam。
    /// WPF 收到 WM_SETCURSOR 后会异步 Mouse.UpdateCursor 重设光标，故标题栏期间用进程级 OverrideCursor
    /// 压成空白，同时立即 SetCursor(NULL) 隐藏并截断消息防 DefWindowProc 设回箭头；离开标题栏即清除。</summary>
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_SETCURSOR)
            return IntPtr.Zero;

        int hitTest = (int)(lParam.ToInt64() & 0xFFFF);
        if (hitTest == HTCAPTION && (_lastInputFromTouch || IsTouchSignature(GetMessageExtraInfo())))
        {
            if (!_captionCursorHidden)
            {
                _captionCursorHidden = true;
                Mouse.OverrideCursor = Cursors.None;
            }
            SetCursor(IntPtr.Zero);
            handled = true;
        }
        else
        {
            ClearCaptionOverride();   // 进入客户区 / 缩放边框等：恢复常规判定（QueryCursor 类处理器）
        }
        return IntPtr.Zero;
    }

    private void OnWindowDeactivated(object? sender, EventArgs e) => ClearCaptionOverride();

    private void ClearCaptionOverride()
    {
        if (!_captionCursorHidden)
            return;
        _captionCursorHidden = false;
        Mouse.OverrideCursor = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (ReferenceEquals(s_current, this))
            s_current = null;
        ComponentDispatcher.ThreadPreprocessMessage -= OnThreadPreprocessMessage;
        _window.Deactivated -= OnWindowDeactivated;
        _window.SourceInitialized -= OnSourceInitialized;
        ClearCaptionOverride();   // 进程级 OverrideCursor 必须清空，避免残留影响其它窗口
        _source?.RemoveHook(_msgHook);
        _source = null;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll")]
    private static extern IntPtr GetMessageExtraInfo();
}
