using System.Threading;
using System.Windows;
using IslandX;
using IslandX.Core;

namespace WeatherProbe;

internal static class SingleInstanceTests
{
    public static bool Run()
    {
        Console.WriteLine("=== 单实例唤醒与升级兼容自检（SingleInstanceGuard / RevealFromActivation）===");
        var pass = 0;
        var fail = 0;

        void RunCase(string name, Func<(bool Ok, string Detail)> body)
        {
            try
            {
                var (ok, detail) = body();
                if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
                else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
            }
            catch (Exception ex)
            {
                fail++;
                Console.WriteLine($"  ✗ {name} —— 抛出异常 {ex.GetType().Name}: {ex.Message}");
            }
        }

        RunCase("1. 二次启动唤醒主实例并退出，主实例释放后可重新获取锁", () =>
        {
            var id = Guid.NewGuid().ToString("N");
            var mutexName = $@"Local\IslandX.Pr2Test.Mutex.{id}";
            var wakeName = $@"Local\IslandX.Pr2Test.Wake.{id}";

            using var woken = new ManualResetEventSlim(false);
            using var primary = SingleInstanceGuard.AcquireOrSignal(mutexName, wakeName, shutdownTakeoverMs: 200, legacyMutexName: null);
            var priOk = primary.IsPrimaryInstance;
            primary.StartListening(() => woken.Set());

            // Win32 Mutex 同线程可重入，需在独立线程模拟第二个进程
            var secIsPrimary = true;
            var second = new Thread(() =>
            {
                using var secondary = SingleInstanceGuard.AcquireOrSignal(mutexName, wakeName, shutdownTakeoverMs: 200, legacyMutexName: null);
                secIsPrimary = secondary.IsPrimaryInstance;
            });
            second.Start();
            second.Join(TimeSpan.FromSeconds(5));
            var wakeOk = woken.Wait(TimeSpan.FromSeconds(2));

            primary.Dispose();
            using var afterRelease = SingleInstanceGuard.AcquireOrSignal(mutexName, wakeName, shutdownTakeoverMs: 200, legacyMutexName: null);
            var reacquireOk = afterRelease.IsPrimaryInstance;

            var ok = priOk && !secIsPrimary && wakeOk && reacquireOk;
            return (ok, $"pri={priOk}, sec={secIsPrimary}, wake={wakeOk}, reacquire={reacquireOk}");
        });

        RunCase("2. 旧实例正在退出收尾（无唤醒事件）时等待接管成功", () =>
        {
            var id = Guid.NewGuid().ToString("N");
            var mutexName = $@"Local\IslandX.Pr2Test.Takeover.{id}";
            var wakeName = $@"Local\IslandX.Pr2Test.TakeoverWake.{id}";

            using var acquired = new ManualResetEventSlim(false);
            var holder = new Thread(() =>
            {
                using var m = new Mutex(initiallyOwned: true, name: mutexName);
                acquired.Set();
                Thread.Sleep(180);
                m.ReleaseMutex();
            });
            holder.Start();
            acquired.Wait(TimeSpan.FromSeconds(2));

            using var takeover = SingleInstanceGuard.AcquireOrSignal(mutexName, wakeName, shutdownTakeoverMs: 1500, legacyMutexName: null);
            var ok = takeover.IsPrimaryInstance;
            holder.Join(TimeSpan.FromSeconds(3));
            return (ok, $"takeover={ok}");
        });

        RunCase("3. 升级兼容：探测到旧版 Global\\ 锁正被持有时静默退让，释放后正常接管", () =>
        {
            var id = Guid.NewGuid().ToString("N");
            var mutexName = $@"Local\IslandX.Pr2Test.New.{id}";
            var wakeName = $@"Local\IslandX.Pr2Test.NewWake.{id}";
            var legacyName = $@"Local\IslandX.Pr2Test.LegacySim.{id}";

            using var legacyReady = new ManualResetEventSlim(false);
            using var releaseLegacy = new ManualResetEventSlim(false);
            var legacyThread = new Thread(() =>
            {
                using var m = new Mutex(initiallyOwned: true, name: legacyName);
                legacyReady.Set();
                releaseLegacy.Wait(TimeSpan.FromSeconds(5));
                m.ReleaseMutex();
            });
            legacyThread.Start();
            legacyReady.Wait(TimeSpan.FromSeconds(2));

            bool blockedWhileLegacyAlive;
            using (var attempt1 = SingleInstanceGuard.AcquireOrSignal(mutexName, wakeName, shutdownTakeoverMs: 200, legacyMutexName: legacyName))
            {
                blockedWhileLegacyAlive = !attempt1.IsPrimaryInstance;
            }

            releaseLegacy.Set();
            legacyThread.Join(TimeSpan.FromSeconds(3));

            bool acquiredAfterLegacyExit;
            using (var attempt2 = SingleInstanceGuard.AcquireOrSignal(mutexName, wakeName, shutdownTakeoverMs: 200, legacyMutexName: legacyName))
            {
                acquiredAfterLegacyExit = attempt2.IsPrimaryInstance;
            }

            var ok = blockedWhileLegacyAlive && acquiredAfterLegacyExit;
            return (ok, $"blocked={blockedWhileLegacyAlive}, afterExit={acquiredAfterLegacyExit}");
        });

        RunCase("4. 旧实例异常崩溃未释放锁（AbandonedMutexException）可安全接管", () =>
        {
            var id = Guid.NewGuid().ToString("N");
            var mutexName = $@"Local\IslandX.Pr2Test.Abandoned.{id}";
            var wakeName = $@"Local\IslandX.Pr2Test.AbandonedWake.{id}";

            // 刻意不调用 ReleaseMutex 模拟进程异常终止；保持 Mutex 句柄存活到接管后释放，确保系统触发 Abandoned 状态
            Mutex? leaked = null;
            var crasher = new Thread(() =>
            {
                leaked = new Mutex(initiallyOwned: true, name: mutexName);
            });
            crasher.Start();
            crasher.Join(TimeSpan.FromSeconds(2));

            try
            {
                using var recovered = SingleInstanceGuard.AcquireOrSignal(mutexName, wakeName, shutdownTakeoverMs: 200, legacyMutexName: null);
                var ok = recovered.IsPrimaryInstance;
                return (ok, $"recovered={ok}");
            }
            finally
            {
                leaked?.Dispose();
            }
        });

        RunCase("5. STA WPF：RevealFromActivation 全屏让位期间静默忽略（零闪烁），非全屏正常恢复显示", () =>
        {
            var result = (Ok: false, Detail: "STA 未执行");
            Exception? error = null;

            var sta = new Thread(() =>
            {
                try
                {
                    if (Application.Current is null)
                    {
                        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                        app.Resources["IconFont"] = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                        app.Resources["UiFont"] = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI");
                    }

                    var win = new IslandWindow();
                    var closed = false;
                    try
                    {
                        win.Visibility = Visibility.Hidden;
                        var skippedInFullscreen = !win.RevealFromActivation(yieldingToFullscreen: true)
                            && win.Visibility == Visibility.Hidden;

                        var revealedNormally = win.RevealFromActivation(yieldingToFullscreen: false)
                            && win.Visibility == Visibility.Visible;

                        win.Close();
                        closed = true;
                        var ignoredAfterClose = !win.RevealFromActivation(yieldingToFullscreen: false);

                        var ok = skippedInFullscreen && revealedNormally && ignoredAfterClose;
                        result = (ok, $"fsSkip={skippedInFullscreen}, reveal={revealedNormally}, postClose={ignoredAfterClose}");
                    }
                    finally
                    {
                        if (!closed) win.Close();
                    }
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            if (!sta.Join(15_000))
                return (false, "STA 超时");

            return error is not null ? (false, $"{error.GetType().Name}: {error.Message}") : result;
        });

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }
}
