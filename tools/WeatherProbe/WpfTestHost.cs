using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace WeatherProbe;

/// <summary>
/// 共享单实例 WPF STA 宿主：全进程复用同一个 STA Dispatcher 与 Application 资源，
/// 避免多个自检用例先后创建不同 STA 线程触发 WPF 线程亲和性异常。
/// </summary>
internal static class WpfTestHost
{
    private static readonly object Gate = new();
    private static Dispatcher? _dispatcher;
    private static Exception? _initError;

    public static (bool Ok, string Detail) Run(Func<(bool Ok, string Detail)> body, int timeoutMs = 15_000)
    {
        var dispatcher = EnsureDispatcher();
        if (dispatcher is null)
            return (false, $"STA 初始化失败: {_initError?.Message ?? "未知错误"}");

        (bool Ok, string Detail) result = (false, "STA 未执行");
        Exception? error = null;
        using var done = new ManualResetEventSlim(false);

        dispatcher.BeginInvoke(() =>
        {
            try
            {
                result = body();
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                done.Set();
            }
        });

        if (!done.Wait(timeoutMs))
            return (false, "STA 超时");

        return error is not null ? (false, $"{error.GetType().Name}: {error.Message}") : result;
    }

    public static void PumpUntil(Func<bool> predicate, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate() && Environment.TickCount64 < deadline)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            if (!predicate()) Thread.Sleep(15);
        }
    }

    private static Dispatcher? EnsureDispatcher()
    {
        lock (Gate)
        {
            if (_dispatcher is not null || _initError is not null)
                return _dispatcher;

            using var ready = new ManualResetEventSlim(false);
            var thread = new Thread(() =>
            {
                try
                {
                    if (Application.Current is null)
                    {
                        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                        app.Resources["IconFont"] = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                        app.Resources["UiFont"] = new FontFamily("Microsoft YaHei UI, Segoe UI");
                    }

                    _dispatcher = Dispatcher.CurrentDispatcher;
                    ready.Set();
                    Dispatcher.Run();
                }
                catch (Exception ex)
                {
                    _initError = ex;
                    ready.Set();
                }
            })
            {
                IsBackground = true,
                Name = "WeatherProbe.WpfTestHost",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait(TimeSpan.FromSeconds(10));
            return _dispatcher;
        }
    }
}
