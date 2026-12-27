using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace InkCanvasForPDF.Services;

/// <summary>触控无光标：只按 WPF 解析出的最终光标判定——默认箭头（null / Arrow）与手形（Hand）
/// 替换为空白光标（Cursors.None），其余光标（自定义笔尖 / 黑板擦 / 系统钢笔 / 十字等）保持。
/// 仅触摸输入生效：通过消息扩展信息签名区分触摸提升的鼠标消息与真鼠标，真鼠标保持原光标。
/// 用进程级 UIElement 类处理器挂 Mouse.QueryCursor 冒泡事件（覆盖主窗口、Popup 浮层、独立窗口等一切元素）；
/// 标题栏等 WindowChrome 非客户区（HTCAPTION）不触发 QueryCursor，由窗口消息钩子 WM_SETCURSOR 补空白光标。</summary>
internal sealed class TouchCursorHider : IDisposable
{
    private const int WM_SETCURSOR = 0x0020;
    private const int HTCAPTION = 2;
    private const long TouchMouseSignature = 0xFF515700;   // 触摸/笔注入鼠标消息的 GetMessageExtraInfo 签名（低 32 位）
    private const long SignatureMask = 0xFFFFFF00;

    private static TouchCursorHider? s_current;
    private static bool s_classHandlerRegistered;

    private readonly Window _window;
    private readonly HwndSourceHook _msgHook;
    private HwndSource? _source;
    private bool _captionCursorHidden;   // 标题栏（HTCAPTION）期间是否已用 OverrideCursor 压住光标
    private bool _lastFromTouch;         // 最近一次鼠标消息是否来自触摸（决定是否替换光标）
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
        // 线程级消息预处理：记录最近一次输入是否来自触摸（覆盖主窗口/Popup/独立窗口所有 HWND）
        ComponentDispatcher.ThreadPreprocessMessage += OnThreadPreprocessMessage;
        // WindowChrome 标题栏非客户区需要窗口消息钩子；句柄就绪后挂载
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
            AttachMessageHook();
        else
            window.SourceInitialized += OnSourceInitialized;
        window.Deactivated += OnWindowDeactivated;
    }

    /// <summary>全局光标查询：仅触摸输入时替换（真鼠标直接返回保持原光标）；未按模式判定，只看最终光标本身；
    /// 不改 Handled，让父级仍按 WPF 原规则覆盖。</summary>
    private static void OnAnyQueryCursor(object sender, QueryCursorEventArgs e)
    {
        if (s_current == null || s_current._disposed || !s_current._lastFromTouch)
            return;
        if (e.Cursor == null || ReferenceEquals(e.Cursor, Cursors.Arrow) || ReferenceEquals(e.Cursor, Cursors.Hand))
            e.Cursor = Cursors.None;
    }

    /// <summary>记录最近一次输入来源：客户区鼠标消息（0x0200-0x020E）与非客户区鼠标消息（0x00A0-0x00AD）
    /// 的 GetMessageExtraInfo 带触摸签名则为触摸提升，否则为真鼠标。</summary>
    private void OnThreadPreprocessMessage(ref MSG msg, ref bool handled)
    {
        int m = msg.message;
        if ((m >= 0x0200 && m <= 0x020E) || (m >= 0x00A0 && m <= 0x00AD))
            _lastFromTouch = IsTouchExtra(GetMessageExtraInfo());
    }

    private static bool IsTouchExtra(IntPtr extra)
        => (unchecked((long)extra.ToInt64()) & SignatureMask) == TouchMouseSignature;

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
        // 仅触摸输入时隐藏标题栏光标；WM_SETCURSOR 自身带触摸签名时同步标记（触摸首帧即生效）
        if (IsTouchExtra(GetMessageExtraInfo()))
            _lastFromTouch = true;
        if (hitTest == HTCAPTION && _lastFromTouch)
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
            ClearCaptionOverride();   // 真鼠标 / 进入客户区 / 缩放边框等：恢复常规光标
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
