using System.Threading;
using System.Windows;
using System.Windows.Threading;
using IslandX;
using IslandX.Contracts;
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

        RunCase("5. SpringValue.Impulse：原地轻弹、连续触发受能量上界约束不越界并自然回稳", () =>
        {
            // 单次脉冲：目标不变，明显弹起后回到精确目标并静止
            var width = new SpringValue(560, stiffness: 260, damping: 20) { RestScale = 25 };
            width.Impulse(420);
            var activeAfterImpulse = !width.IsAtRest && width.Velocity == 420 && width.Target == 560;

            var singlePeak = width.Current;
            for (var i = 0; i < 480; i++)
            {
                width.Update(1.0 / 240.0);
                if (width.Current > singlePeak) singlePeak = width.Current;
            }

            var singleOk = activeAfterImpulse
                && singlePeak > 570 && singlePeak < 575
                && width.IsAtRest && width.Current == 560;

            // 100Hz 连续触发：能量上界确保宽高永远落在 640×168 分层窗口与工具栏高度预算（≤151.9）以内
            var spamWidth = new SpringValue(560, stiffness: 260, damping: 20) { RestScale = 25 };
            var spamHeight = new SpringValue(140, stiffness: 220, damping: 20) { RestScale = 25 };
            var maxW = spamWidth.Current;
            var maxH = spamHeight.Current;
            for (var i = 0; i < 720; i++)
            {
                if (i < 240 && i % 2 == 0)
                {
                    spamWidth.Impulse(420);
                    spamHeight.Impulse(160);
                }

                spamWidth.Update(1.0 / 240.0);
                spamHeight.Update(1.0 / 240.0);
                if (spamWidth.Current > maxW) maxW = spamWidth.Current;
                if (spamHeight.Current > maxH) maxH = spamHeight.Current;
            }

            var spamBounded = maxW <= 587 && maxH <= 151.5
                && spamWidth.IsAtRest && spamWidth.Current == 560
                && spamHeight.IsAtRest && spamHeight.Current == 140;

            // 处于大幅过冲回程（超出脉冲能量上界）时，Impulse 不应把回程速度截停
            var overshoot = new SpringValue(68, stiffness: 300, damping: 19) { RestScale = 25 };
            overshoot.SetTarget(560);
            var hitPeak = false;
            for (var i = 0; i < 240; i++)
            {
                overshoot.Update(1.0 / 240.0);
                if (overshoot.Current > 600 && overshoot.Velocity < 0)
                {
                    var velBefore = overshoot.Velocity;
                    overshoot.Impulse(420);
                    hitPeak = Math.Abs(overshoot.Velocity - velBefore) < 1e-6;
                    break;
                }
            }

            var ok = singleOk && spamBounded && hitPeak;
            return (ok, $"single={singleOk}(pk={singlePeak:F1}), spam={spamBounded}(w={maxW:F1},h={maxH:F1}), overshootKeep={hitPeak}");
        });

        var staResults = RunStaRevealCases();
        foreach (var (name, ok, detail) in staResults)
        {
            RunCase(name, () => (ok, detail));
        }

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private static List<(string Name, bool Ok, string Detail)> RunStaRevealCases()
    {
        var results = new List<(string Name, bool Ok, string Detail)>();

        static void PumpUntil(Func<bool> predicate, int timeoutMs)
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

        static IslandActivity SampleActivity() => new()
        {
            Id = "clock:test",
            ProviderId = "clock",
            Priority = ActivityPriority.Low,
            Title = "13:20",
            Subtitle = "周四",
        };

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

                // 用例 6：全屏让位静默 + 胶囊/灵动点态唤醒短暂展开并在到期后自动收回原态
                try
                {
                    var win = new IslandWindow();
                    var closed = false;
                    try
                    {
                        var scheduler = new ActivityScheduler();
                        win.BindScheduler(scheduler);
                        scheduler.Pin("clock", SampleActivity());
                        PumpUntil(() => win.CurrentVisualState == IslandVisualState.Pill, 1500);
                        var pillReady = win.CurrentVisualState == IslandVisualState.Pill;

                        win.Visibility = Visibility.Hidden;
                        var skippedInFullscreen = !win.RevealFromActivation(yieldingToFullscreen: true)
                            && win.Visibility == Visibility.Hidden
                            && win.CurrentVisualState == IslandVisualState.Pill
                            && !win.IsAutoCollapsePending;

                        var expandedFromPill = win.RevealFromActivation(yieldingToFullscreen: false)
                            && win.Visibility == Visibility.Visible
                            && win.CurrentVisualState == IslandVisualState.Expanded
                            && win.IsAutoCollapsePending;

                        win.Collapse();
                        var collapsedBackToPill = win.CurrentVisualState == IslandVisualState.Pill
                            && !win.IsAutoCollapsePending;

                        // 灵动点模式下唤醒短暂展开，并验证真实宽限计时器到期后自动退回灵动点
                        win.SetDotMode(true);
                        var dotReady = win.CurrentVisualState == IslandVisualState.Dot;
                        var expandedFromDot = win.RevealFromActivation(yieldingToFullscreen: false)
                            && win.CurrentVisualState == IslandVisualState.Expanded
                            && win.IsAutoCollapsePending;

                        PumpUntil(() => win.CurrentVisualState == IslandVisualState.Dot && !win.IsAutoCollapsePending, 5000);
                        var autoReturnedToDot = win.CurrentVisualState == IslandVisualState.Dot
                            && !win.IsAutoCollapsePending;

                        win.Close();
                        closed = true;
                        var ignoredAfterClose = !win.RevealFromActivation(yieldingToFullscreen: false)
                            && !win.IsAutoCollapsePending;

                        var ok = pillReady && skippedInFullscreen && expandedFromPill
                            && collapsedBackToPill && dotReady && expandedFromDot
                            && autoReturnedToDot && ignoredAfterClose;
                        results.Add((
                            "6. STA WPF：RevealFromActivation 全屏静默，胶囊/灵动点态短暂展开并自动收回原态",
                            ok,
                            $"pill={pillReady}, fsSkip={skippedInFullscreen}, expPill={expandedFromPill}, backPill={collapsedBackToPill}, dot={dotReady}, expDot={expandedFromDot}, autoDot={autoReturnedToDot}, postClose={ignoredAfterClose}"));
                    }
                    finally
                    {
                        if (!closed) win.Close();
                    }
                }
                catch (Exception ex)
                {
                    results.Add(("6. STA WPF：RevealFromActivation 全屏静默，胶囊/灵动点态短暂展开并自动收回原态", false, $"{ex.GetType().Name}: {ex.Message}"));
                }

                // 用例 7：空灵动点与已展开态（手动展开 / 连续唤醒）原地轻弹反馈，不误改手动展开寿命
                try
                {
                    var win = new IslandWindow();
                    var closed = false;
                    try
                    {
                        // 无活动（空灵动点）：静止态下唤醒应直接唤起弹簧轻弹
                        var emptyDotBounce = win.CurrentVisualState == IslandVisualState.Dot
                            && !win.IsMorphAnimating
                            && win.RevealFromActivation(yieldingToFullscreen: false)
                            && win.CurrentVisualState == IslandVisualState.Dot
                            && !win.IsAutoCollapsePending
                            && win.IsMorphAnimating;

                        var scheduler = new ActivityScheduler();
                        win.BindScheduler(scheduler);
                        scheduler.Pin("clock", SampleActivity());
                        PumpUntil(() => win.CurrentVisualState == IslandVisualState.Pill, 1500);

                        // 手动展开（非唤醒触发）：再次唤醒应原地轻弹，但不得私自启动自动收回计时器
                        win.ToggleExpanded();
                        var manualExpanded = win.CurrentVisualState == IslandVisualState.Expanded
                            && !win.IsAutoCollapsePending;
                        var manualBounceKeepOpen = win.RevealFromActivation(yieldingToFullscreen: false)
                            && win.CurrentVisualState == IslandVisualState.Expanded
                            && !win.IsAutoCollapsePending
                            && win.IsMorphAnimating;

                        // 由唤醒展开后再次唤醒：保持展开且自动收回计时器持续有效
                        win.Collapse();
                        var firstWake = win.RevealFromActivation(yieldingToFullscreen: false)
                            && win.CurrentVisualState == IslandVisualState.Expanded
                            && win.IsAutoCollapsePending;
                        var secondWake = win.RevealFromActivation(yieldingToFullscreen: false)
                            && win.CurrentVisualState == IslandVisualState.Expanded
                            && win.IsAutoCollapsePending
                            && win.IsMorphAnimating;

                        win.Close();
                        closed = true;

                        var ok = emptyDotBounce && manualExpanded && manualBounceKeepOpen && firstWake && secondWake;
                        results.Add((
                            "7. STA WPF：空灵动点与已展开态唤醒触发原地轻弹，不劫持手动展开",
                            ok,
                            $"emptyDot={emptyDotBounce}, manual={manualExpanded}, keepOpen={manualBounceKeepOpen}, wake1={firstWake}, wake2={secondWake}"));
                    }
                    finally
                    {
                        if (!closed) win.Close();
                    }
                }
                catch (Exception ex)
                {
                    results.Add(("7. STA WPF：空灵动点与已展开态唤醒触发原地轻弹，不劫持手动展开", false, $"{ex.GetType().Name}: {ex.Message}"));
                }
            }
            catch (Exception ex)
            {
                results.Add(("6-7. STA WPF：RevealFromActivation 视觉反馈自检", false, $"{ex.GetType().Name}: {ex.Message}"));
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        if (!sta.Join(20_000))
        {
            results.Add(("6-7. STA WPF：RevealFromActivation 视觉反馈自检", false, "STA 超时"));
        }

        return results;
    }
}
