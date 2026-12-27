using System;
using System.Reflection;
using System.Threading;
using System.Windows.Input.StylusPlugIns;
using System.Windows.Threading;

namespace InkCanvasForPDF.Services;

/// <summary>时间笔锋湿墨的独立 STA 渲染线程（全局单例）。
/// 渲染线程只承载时间笔锋叠加层的视觉树（HostVisual + VisualTarget 跨线程合成），不访问 UI 线程对象；
/// 启动失败时 TryGetDispatcher 返回 false，调用方自动回退到 UI 线程渲染。</summary>
internal static class InkRenderThread
{
    private static readonly object _gate = new();
    private static Dispatcher? _dispatcher;
    private static bool _started;
    private static bool _failed;

    /// <summary>获取（首次调用懒启动）渲染线程的 Dispatcher；启动失败返回 false（调用方走回退）。</summary>
    public static bool TryGetDispatcher(out Dispatcher dispatcher)
    {
        dispatcher = null!;
        lock (_gate)
        {
            if (_failed)
                return false;
            if (!_started)
            {
                _started = true;
                try
                {
                    using var ready = new ManualResetEventSlim(false);
                    Dispatcher? threadDispatcher = null;
                    Exception? startError = null;
                    var thread = new Thread(() =>
                    {
                        try
                        {
                            var d = Dispatcher.CurrentDispatcher;
                            threadDispatcher = d;
                            ready.Set();
                            Dispatcher.Run();
                        }
                        catch (Exception ex)
                        {
                            startError = ex;
                            ready.Set();
                        }
                    })
                    {
                        Name = "InkRenderThread",
                        Priority = ThreadPriority.Highest,
                        IsBackground = true,
                    };
                    thread.SetApartmentState(ApartmentState.STA);
                    thread.Start();
                    if (!ready.Wait(TimeSpan.FromSeconds(10)) || threadDispatcher == null)
                    {
                        _failed = true;
                        if (startError != null)
                            App.Log("InkRenderThread", startError);
                        return false;
                    }
                    _dispatcher = threadDispatcher;
                }
                catch (Exception ex)
                {
                    _failed = true;
                    App.Log("InkRenderThread", ex);
                    return false;
                }
            }
            if (_dispatcher == null)
            {
                _failed = true;
                return false;
            }
            dispatcher = _dispatcher;
            return true;
        }
    }

    /// <summary>向渲染线程投递（Send 优先级，不排 UI 线程队列）；动作异常写 error.log。</summary>
    public static void Post(Action action)
    {
        var d = _dispatcher;
        if (d == null)
            return;
        try
        {
            d.BeginInvoke(DispatcherPriority.Send, new Action(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    App.Log("TimePressureRender", ex);
                }
            }));
        }
        catch (Exception ex)
        {
            App.Log("TimePressureRender", ex);
        }
    }

    // ────────── MediaContext.RenderComplete 等待（反射，参考希沃 DynamicRendererThreadManager） ──────────

    private static readonly object _reflectionGate = new();
    private static MethodInfo? _mediaContextFrom;
    private static EventInfo? _renderCompleteEvent;
    private static bool _reflectionTried;
    private static bool _reflectionOk;
    private static bool _reflectionLogged;

    private static bool EnsureReflection()
    {
        if (_reflectionTried)
            return _reflectionOk;
        lock (_reflectionGate)
        {
            if (_reflectionTried)
                return _reflectionOk;
            _reflectionTried = true;
            try
            {
                var mediaContextType = typeof(StylusPlugIn).Assembly.GetType("System.Windows.Media.MediaContext");
                if (mediaContextType != null)
                {
                    var from = mediaContextType.GetMethod("From",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                        null, new[] { typeof(Dispatcher) }, null);
                    var evt = mediaContextType.GetEvent("RenderComplete", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (from != null && evt != null && evt.AddMethod != null && evt.RemoveMethod != null)
                    {
                        _mediaContextFrom = from;
                        _renderCompleteEvent = evt;
                        _reflectionOk = true;
                    }
                }
            }
            catch (Exception ex)
            {
                ConsoleLog.Write("时间笔锋", $"MediaContext 反射失败: {ex.GetType().Name}");
            }
            if (!_reflectionOk && !_reflectionLogged)
            {
                _reflectionLogged = true;
                ConsoleLog.Write("时间笔锋", "MediaContext.RenderComplete 不可用，渲染完成等待降级为直接回调");
            }
            return _reflectionOk;
        }
    }

    /// <summary>在指定 Dispatcher 线程等待其 MediaContext 完成一次渲染后回调 callback（在目标线程执行）。
    /// 反射不可用/Dispatcher 已关闭/超时 50ms 时直接回调兜底（不阻塞、不影响书写）。</summary>
    public static void WaitForRenderComplete(Dispatcher dispatcher, Action callback)
    {
        if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            callback();
            return;
        }
        if (!dispatcher.CheckAccess())
        {
            try
            {
                dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => WaitForRenderComplete(dispatcher, callback)));
            }
            catch
            {
                callback();
            }
            return;
        }
        if (!EnsureReflection())
        {
            callback();
            return;
        }
        object? mediaContext = null;
        try
        {
            mediaContext = _mediaContextFrom!.Invoke(null, new object[] { dispatcher });
        }
        catch (Exception ex)
        {
            ConsoleLog.Write("时间笔锋", $"MediaContext.From 失败: {ex.GetType().Name}");
        }
        if (mediaContext == null)
        {
            callback();
            return;
        }

        int done = 0;
        DispatcherTimer? timer = null;
        EventHandler handler = null!;
        Action complete = () =>
        {
            if (Interlocked.Exchange(ref done, 1) != 0)
                return;
            try { timer?.Stop(); } catch { }
            try { _renderCompleteEvent!.RemoveMethod!.Invoke(mediaContext, new object[] { handler }); } catch { }
            try { callback(); }
            catch (Exception ex) { App.Log("TimePressureRender", ex); }
        };
        handler = (_, _) => complete();
        try
        {
            _renderCompleteEvent!.AddMethod!.Invoke(mediaContext, new object[] { handler });
        }
        catch (Exception ex)
        {
            ConsoleLog.Write("时间笔锋", $"RenderComplete 订阅失败: {ex.GetType().Name}");
            callback();
            return;
        }
        timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(50),
        };
        timer.Tick += (_, _) =>
        {
            timer!.Stop();
            complete();
        };
        timer.Start();
    }

    /// <summary>应用退出时关闭渲染线程（异步，不阻塞关闭）。</summary>
    public static void Shutdown()
    {
        lock (_gate)
        {
            if (_dispatcher == null)
                return;
            try
            {
                _dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
            }
            catch (Exception ex)
            {
                App.Log("InkRenderThread", ex);
            }
            _dispatcher = null;
        }
    }
}
