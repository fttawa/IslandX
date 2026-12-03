using System.Diagnostics;
using System.Threading;
using IslandX.Contracts;
using IslandX.Core;
using IslandX.Providers;
using Windows.Networking.Connectivity;

namespace WeatherProbe;

internal static class NetworkStatusTests
{
    public static bool Run()
    {
        Console.WriteLine("=== 网络状态切换回归自检（NetworkStatusProvider，离线确定性）===");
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

        RunCase("1. 连通级别映射、4 类状态转换判据与 Unknown/同态/大小写空白/空名边界", () =>
        {
            var mapOk = NetworkStatusProvider.MapConnectivityLevel(NetworkConnectivityLevel.InternetAccess) == NetworkConnectivityState.Online
                && NetworkStatusProvider.MapConnectivityLevel(NetworkConnectivityLevel.LocalAccess) == NetworkConnectivityState.CaptiveOrLocal
                && NetworkStatusProvider.MapConnectivityLevel(NetworkConnectivityLevel.ConstrainedInternetAccess) == NetworkConnectivityState.CaptiveOrLocal
                && NetworkStatusProvider.MapConnectivityLevel(NetworkConnectivityLevel.None) == NetworkConnectivityState.Offline;

            var normOk = NetworkStatusProvider.NormalizeNetworkName(null) is null
                && NetworkStatusProvider.NormalizeNetworkName("   ") is null
                && NetworkStatusProvider.NormalizeNetworkName("  Home-5G \t") == "Home-5G";

            var unknownIgnored =
                NetworkStatusProvider.BuildTransitionActivity(
                    new NetworkSnapshot(NetworkConnectivityState.Unknown, null),
                    new NetworkSnapshot(NetworkConnectivityState.Online, "Home-5G")) is null
                && NetworkStatusProvider.BuildTransitionActivity(
                    new NetworkSnapshot(NetworkConnectivityState.Online, "Home-5G"),
                    new NetworkSnapshot(NetworkConnectivityState.Unknown, null)) is null;

            var sameStateIgnored =
                NetworkStatusProvider.BuildTransitionActivity(
                    new NetworkSnapshot(NetworkConnectivityState.Offline, null),
                    new NetworkSnapshot(NetworkConnectivityState.Offline, null)) is null
                && NetworkStatusProvider.BuildTransitionActivity(
                    new NetworkSnapshot(NetworkConnectivityState.CaptiveOrLocal, "Campus"),
                    new NetworkSnapshot(NetworkConnectivityState.CaptiveOrLocal, "Hotel")) is null
                && NetworkStatusProvider.BuildTransitionActivity(
                    new NetworkSnapshot(NetworkConnectivityState.Online, "Home-5G"),
                    new NetworkSnapshot(NetworkConnectivityState.Online, "Home-5G")) is null
                && NetworkStatusProvider.BuildTransitionActivity(
                    new NetworkSnapshot(NetworkConnectivityState.Online, "Home-5G"),
                    new NetworkSnapshot(NetworkConnectivityState.Online, "  home-5g ")) is null
                && NetworkStatusProvider.BuildTransitionActivity(
                    new NetworkSnapshot(NetworkConnectivityState.Online, "Home-5G"),
                    new NetworkSnapshot(NetworkConnectivityState.Online, null)) is null
                && NetworkStatusProvider.BuildTransitionActivity(
                    new NetworkSnapshot(NetworkConnectivityState.Online, null),
                    new NetworkSnapshot(NetworkConnectivityState.Online, "Home-5G")) is null
                && NetworkStatusProvider.BuildTransitionActivity(
                    new NetworkSnapshot(NetworkConnectivityState.Online, null),
                    new NetworkSnapshot(NetworkConnectivityState.Online, "   ")) is null;

            var offline = NetworkStatusProvider.BuildTransitionActivity(
                new NetworkSnapshot(NetworkConnectivityState.Online, "Home-5G"),
                new NetworkSnapshot(NetworkConnectivityState.Offline, null));
            var offlineOk = offline is
            {
                Id: "network:offline",
                ProviderId: NetworkStatusProvider.ProviderKey,
                Priority: ActivityPriority.High,
                Glyph: "\uF384",
                Title: "网络已断开",
                WantsMainSlot: true,
                AutoDismissAfter: not null,
            };

            var captiveNamed = NetworkStatusProvider.BuildTransitionActivity(
                new NetworkSnapshot(NetworkConnectivityState.Online, "Campus-WiFi"),
                new NetworkSnapshot(NetworkConnectivityState.CaptiveOrLocal, " Campus-WiFi "));
            var captiveAnon = NetworkStatusProvider.BuildTransitionActivity(
                new NetworkSnapshot(NetworkConnectivityState.Offline, null),
                new NetworkSnapshot(NetworkConnectivityState.CaptiveOrLocal, "   "));
            var captiveOk = captiveNamed is
                {
                    Id: "network:captive",
                    Priority: ActivityPriority.High,
                    Glyph: "\uE7BA",
                    Title: "网络受限",
                    WantsMainSlot: true,
                    AutoDismissAfter: not null,
                }
                && captiveNamed.Subtitle is not null && captiveNamed.Subtitle.Contains("Campus-WiFi", StringComparison.Ordinal)
                && captiveAnon is { Id: "network:captive", Subtitle: "可能需要网页认证" };

            var onlineNamed = NetworkStatusProvider.BuildTransitionActivity(
                new NetworkSnapshot(NetworkConnectivityState.Offline, null),
                new NetworkSnapshot(NetworkConnectivityState.Online, " Home-5G "));
            var onlineAnon = NetworkStatusProvider.BuildTransitionActivity(
                new NetworkSnapshot(NetworkConnectivityState.CaptiveOrLocal, "Campus-WiFi"),
                new NetworkSnapshot(NetworkConnectivityState.Online, null));
            var onlineOk = onlineNamed is
                {
                    Id: "network:online",
                    Priority: ActivityPriority.High,
                    Glyph: "\uE701",
                    Title: "网络已恢复",
                    Subtitle: "Home-5G",
                    WantsMainSlot: true,
                    AutoDismissAfter: not null,
                }
                && onlineAnon is { Id: "network:online", Subtitle: null };

            var switched = NetworkStatusProvider.BuildTransitionActivity(
                new NetworkSnapshot(NetworkConnectivityState.Online, "Home-5G"),
                new NetworkSnapshot(NetworkConnectivityState.Online, "  Office-5G "));
            var switchedOk = switched is
            {
                Id: "network:switched",
                ProviderId: NetworkStatusProvider.ProviderKey,
                Priority: ActivityPriority.High,
                Glyph: "\uE701",
                Title: "已切换网络",
                Subtitle: "Office-5G",
                WantsMainSlot: true,
                AutoDismissAfter: not null,
            };

            var ok = mapOk && normOk && unknownIgnored && sameStateIgnored
                && offlineOk && captiveOk && onlineOk && switchedOk;
            return (ok,
                $"map={mapOk}, norm={normOk}, unk={unknownIgnored}, same={sameStateIgnored}, "
                + $"off={offlineOk}, cap={captiveOk}, on={onlineOk}, sw={switchedOk}");
        });

        RunCase("2. 启动静默不弹窗；同态、大小写/空白差异与瞬态空名不误报，切新名后正常触发", () =>
        {
            var current = new NetworkSnapshot(NetworkConnectivityState.Online, "  Home-5G ");
            var probeCount = 0;
            var received = new List<IslandActivity>();
            using var gotOne = new ManualResetEventSlim(false);

            var provider = new NetworkStatusProvider(
                probe: () =>
                {
                    Interlocked.Increment(ref probeCount);
                    return current;
                },
                debounceMs: 40,
                subscribeSystemEvents: false);

            provider.ActivityChanged += act =>
            {
                if (act is null) return;
                lock (received) received.Add(act);
                gotOne.Set();
            };

            try
            {
                provider.StartAsync().GetAwaiter().GetResult();
                Thread.Sleep(100);
                var silentStart = received.Count == 0 && Volatile.Read(ref probeCount) == 1;

                // 同态重复 + 大小写与空白差异 + 瞬态读不到名称（null）+ 恢复原名：一律不误报
                NetworkSnapshot[] noisy =
                [
                    new(NetworkConnectivityState.Online, "Home-5G"),
                    new(NetworkConnectivityState.Online, "  home-5g\t"),
                    new(NetworkConnectivityState.Online, null),
                    new(NetworkConnectivityState.Online, "HOME-5G"),
                ];

                foreach (var snap in noisy)
                {
                    var before = Volatile.Read(ref probeCount);
                    current = snap;
                    provider.NotifyNetworkChangeForTest();
                    WaitUntil(() => Volatile.Read(ref probeCount) > before, 1500);
                    Thread.Sleep(30);
                }

                var noFalseAlarm = received.Count == 0;

                // 真正切换到另一个网络（且证明先前的 null 没冲掉已记住的 "Home-5G" 基线）
                current = new NetworkSnapshot(NetworkConnectivityState.Online, "Office-5G");
                provider.NotifyNetworkChangeForTest();
                var switchedFired = gotOne.Wait(1500)
                    && received.Count == 1
                    && received[0] is { Id: "network:switched", Subtitle: "Office-5G" };

                // 启动采样抛异常时保持 Unknown 基线：首次有效事件只建基线不误报，下一次真实变更才报
                var throwInitial = true;
                var fallbackSnap = new NetworkSnapshot(NetworkConnectivityState.Online, "Studio-5G");
                var fallbackProbes = 0;
                var fallbackEvents = new List<IslandActivity>();
                using var gotFallback = new ManualResetEventSlim(false);

                var fallbackProvider = new NetworkStatusProvider(
                    probe: () =>
                    {
                        Interlocked.Increment(ref fallbackProbes);
                        if (throwInitial) throw new InvalidOperationException("winrt unavailable");
                        return fallbackSnap;
                    },
                    debounceMs: 40,
                    subscribeSystemEvents: false);

                fallbackProvider.ActivityChanged += act =>
                {
                    if (act is null) return;
                    lock (fallbackEvents) fallbackEvents.Add(act);
                    gotFallback.Set();
                };

                try
                {
                    fallbackProvider.StartAsync().GetAwaiter().GetResult();
                    throwInitial = false;

                    var beforeLearn = Volatile.Read(ref fallbackProbes);
                    fallbackProvider.NotifyNetworkChangeForTest();
                    WaitUntil(() => Volatile.Read(ref fallbackProbes) > beforeLearn, 1500);
                    Thread.Sleep(30);
                    var learnSilent = fallbackEvents.Count == 0;

                    fallbackSnap = new NetworkSnapshot(NetworkConnectivityState.Offline, null);
                    fallbackProvider.NotifyNetworkChangeForTest();
                    var afterLearnFired = gotFallback.Wait(1500)
                        && fallbackEvents.Count == 1
                        && fallbackEvents[0].Id == "network:offline";

                    var ok = silentStart && noFalseAlarm && switchedFired && learnSilent && afterLearnFired;
                    return (ok,
                        $"silent={silentStart}, noFalse={noFalseAlarm}, switched={switchedFired}, "
                        + $"learnSilent={learnSilent}, afterLearn={afterLearnFired}");
                }
                finally
                {
                    fallbackProvider.Stop();
                }
            }
            finally
            {
                provider.Stop();
            }
        });

        RunCase("3. 端到端四类状态流转（断网 → 受限 → 恢复 → 在线切换 Wi-Fi）", () =>
        {
            var current = new NetworkSnapshot(NetworkConnectivityState.Online, "Home-5G");
            var received = new List<IslandActivity>();
            using var stepSignal = new AutoResetEvent(false);

            var provider = new NetworkStatusProvider(
                probe: () => current,
                debounceMs: 35,
                subscribeSystemEvents: false);

            provider.ActivityChanged += act =>
            {
                if (act is null) return;
                lock (received) received.Add(act);
                stepSignal.Set();
            };

            try
            {
                provider.StartAsync().GetAwaiter().GetResult();

                NetworkSnapshot[] steps =
                [
                    new(NetworkConnectivityState.Offline, null),
                    new(NetworkConnectivityState.CaptiveOrLocal, "Campus-WiFi"),
                    new(NetworkConnectivityState.Online, "Campus-WiFi"),
                    new(NetworkConnectivityState.Online, "Lab-5G"),
                ];

                foreach (var snap in steps)
                {
                    current = snap;
                    provider.NotifyNetworkChangeForTest();
                    if (!stepSignal.WaitOne(1500))
                        return (false, $"步骤 {snap.State}/{snap.NetworkName} 超时未收到通知，已收 {received.Count} 条");
                }

                string[] ids;
                string?[] subs;
                lock (received)
                {
                    ids = received.Select(a => a.Id).ToArray();
                    subs = received.Select(a => a.Subtitle).ToArray();
                }

                var ok = ids.SequenceEqual(["network:offline", "network:captive", "network:online", "network:switched"])
                    && subs[1] == "Campus-WiFi · 可能需要认证"
                    && subs[2] == "Campus-WiFi"
                    && subs[3] == "Lab-5G";
                return (ok, $"ids=[{string.Join(",", ids)}], subs=[{string.Join(" | ", subs)}]");
            }
            finally
            {
                provider.Stop();
            }
        });

        RunCase("4. 800ms 防抖窗口合并连续高频抖动为单次探测与单条最终通知", () =>
        {
            var debounceMs = NetworkStatusProvider.DebounceMs;
            if (debounceMs != 800)
                return (false, $"DebounceMs={debounceMs} != 800");

            var current = new NetworkSnapshot(NetworkConnectivityState.Online, "Home-5G");
            var probeCount = 0;
            var received = new List<IslandActivity>();
            using var fired = new ManualResetEventSlim(false);

            var provider = new NetworkStatusProvider(
                probe: () =>
                {
                    Interlocked.Increment(ref probeCount);
                    return current;
                },
                debounceMs: NetworkStatusProvider.DebounceMs,
                subscribeSystemEvents: false);

            provider.ActivityChanged += act =>
            {
                if (act is null) return;
                lock (received) received.Add(act);
                fired.Set();
            };

            try
            {
                provider.StartAsync().GetAwaiter().GetResult();
                var baselineProbes = Volatile.Read(ref probeCount);

                // 在 360ms 内连续抖动 4 次，每次触发都重置 800ms 防抖计时器
                NetworkSnapshot[] burst =
                [
                    new(NetworkConnectivityState.Offline, null),
                    new(NetworkConnectivityState.Online, "Home-5G"),
                    new(NetworkConnectivityState.CaptiveOrLocal, "Hotel-WiFi"),
                    new(NetworkConnectivityState.Offline, null),
                ];

                var lastTrigger = Stopwatch.StartNew();
                for (var i = 0; i < burst.Length; i++)
                {
                    current = burst[i];
                    lastTrigger.Restart();
                    provider.NotifyNetworkChangeForTest();
                    if (i < burst.Length - 1) Thread.Sleep(120);
                }

                // 末次触发后 350ms 时仍处于 800ms 防抖窗内，绝不应提前探测或弹窗
                Thread.Sleep(350);
                var stillQuiet = Volatile.Read(ref probeCount) == baselineProbes && received.Count == 0;

                var arrived = fired.Wait(2000);
                var elapsedAfterLastMs = lastTrigger.ElapsedMilliseconds;
                // 再静默观察 250ms，确认没有二次残留回调
                Thread.Sleep(250);

                var deltaProbes = Volatile.Read(ref probeCount) - baselineProbes;
                var ok = stillQuiet
                    && arrived
                    && elapsedAfterLastMs >= 700
                    && deltaProbes == 1
                    && received.Count == 1
                    && received[0].Id == "network:offline";
                return (ok,
                    $"quiet={stillQuiet}, arrived={arrived}, afterLast={elapsedAfterLastMs}ms, "
                    + $"deltaProbes={deltaProbes}, count={received.Count}");
            }
            finally
            {
                provider.Stop();
            }
        });

        RunCase("5. Stop() 取消挂起防抖、拦截 StartAsync() 竞态返回并支持重新启动", () =>
        {
            // 5a: 挂起防抖期间 Stop() 必须销毁定时器，绝不产生残留回调
            var current = new NetworkSnapshot(NetworkConnectivityState.Online, "Home-5G");
            var probeCount = 0;
            var received = new List<IslandActivity>();

            var provider = new NetworkStatusProvider(
                probe: () =>
                {
                    Interlocked.Increment(ref probeCount);
                    return current;
                },
                debounceMs: 220,
                subscribeSystemEvents: false);

            provider.ActivityChanged += act =>
            {
                if (act is null) return;
                lock (received) received.Add(act);
            };

            provider.StartAsync().GetAwaiter().GetResult();
            var probesAfterStart = Volatile.Read(ref probeCount);
            current = new NetworkSnapshot(NetworkConnectivityState.Offline, null);
            provider.NotifyNetworkChangeForTest();
            Thread.Sleep(40);
            provider.Stop();
            Thread.Sleep(350);
            var cancelledCleanly = Volatile.Read(ref probeCount) == probesAfterStart && received.Count == 0;

            // 5b: StartAsync() 正在后台执行 _probe 时调用 Stop()，await 返回后必须安全退出且不滞留运行态
            using var probeEntered = new ManualResetEventSlim(false);
            using var allowProbeReturn = new ManualResetEventSlim(false);
            var raceProbes = 0;
            var raceEvents = 0;

            var raceProvider = new NetworkStatusProvider(
                probe: () =>
                {
                    var n = Interlocked.Increment(ref raceProbes);
                    if (n == 1)
                    {
                        probeEntered.Set();
                        allowProbeReturn.Wait(3000);
                        return new NetworkSnapshot(NetworkConnectivityState.Online, "Home-5G");
                    }

                    return new NetworkSnapshot(NetworkConnectivityState.Offline, null);
                },
                debounceMs: 30,
                subscribeSystemEvents: false);

            raceProvider.ActivityChanged += act =>
            {
                if (act is not null) Interlocked.Increment(ref raceEvents);
            };

            var startTask = raceProvider.StartAsync();
            var entered = probeEntered.Wait(2000);
            raceProvider.Stop();
            allowProbeReturn.Set();
            var startCompleted = startTask.Wait(2000) && startTask.IsCompletedSuccessfully;

            // Stop 之后再触发通知必须被彻底忽略
            raceProvider.NotifyNetworkChangeForTest();
            Thread.Sleep(120);
            var raceSafe = entered && startCompleted && Volatile.Read(ref raceProbes) == 1 && Volatile.Read(ref raceEvents) == 0;

            // 5c: Stop() 之后再次 StartAsync()（对应托盘/设置关闭后再开启）应重新静默采样并恢复响应
            using var restartFired = new ManualResetEventSlim(false);
            var restartSnap = new NetworkSnapshot(NetworkConnectivityState.Offline, null);
            IslandActivity? restartedActivity = null;

            var restartProvider = new NetworkStatusProvider(
                probe: () => restartSnap,
                debounceMs: 35,
                subscribeSystemEvents: false);

            restartProvider.ActivityChanged += act =>
            {
                if (act is null) return;
                restartedActivity = act;
                restartFired.Set();
            };

            try
            {
                restartProvider.StartAsync().GetAwaiter().GetResult();
                restartProvider.Stop();

                restartProvider.StartAsync().GetAwaiter().GetResult();
                Thread.Sleep(70);
                var silentOnRestart = restartedActivity is null;

                restartSnap = new NetworkSnapshot(NetworkConnectivityState.Online, "Studio-5G");
                restartProvider.NotifyNetworkChangeForTest();
                var worksAfterRestart = restartFired.Wait(1500)
                    && restartedActivity is { Id: "network:online", Subtitle: "Studio-5G" };

                var ok = cancelledCleanly && raceSafe && silentOnRestart && worksAfterRestart;
                return (ok,
                    $"cancel={cancelledCleanly}, raceSafe={raceSafe}, "
                    + $"restartSilent={silentOnRestart}, restartWork={worksAfterRestart}");
            }
            finally
            {
                restartProvider.Stop();
            }
        });

        RunCase("6. ActivityScheduler 集成：占主位且不被媒体歌词刷新挤掉，仍让位于 Critical 预警", () =>
        {
            var current = new NetworkSnapshot(NetworkConnectivityState.Online, "Home-5G");
            var network = new NetworkStatusProvider(
                probe: () => current,
                debounceMs: 30,
                subscribeSystemEvents: false);
            var media = new StubProvider("media");
            var weather = new StubProvider("weather");
            var scheduler = new ActivityScheduler();

            scheduler.Register(media);
            scheduler.Register(weather);
            scheduler.Register(network);

            try
            {
                scheduler.StartAllAsync().GetAwaiter().GetResult();

                media.Emit(new IslandActivity
                {
                    Id = "media:song",
                    ProviderId = "media",
                    Priority = ActivityPriority.Normal,
                    Title = "Song A",
                    Lyric = "Line 1",
                });

                using var networkWon = new ManualResetEventSlim(false);
                scheduler.WinnerChanged += set =>
                {
                    if (set.Main?.Id == "network:switched") networkWon.Set();
                };

                current = new NetworkSnapshot(NetworkConnectivityState.Online, "Office-5G");
                network.NotifyNetworkChangeForTest();
                var tookMain = networkWon.Wait(1500);

                // 模拟媒体歌词 110ms 持续推送，不应把 High 优先级的切网主位挤掉
                media.Emit(new IslandActivity
                {
                    Id = "media:song",
                    ProviderId = "media",
                    Priority = ActivityPriority.Normal,
                    Title = "Song A",
                    Lyric = "Line 2",
                });
                var keptOverMedia = scheduler.Peek() is { Id: "network:switched", Subtitle: "Office-5G" };

                // Critical 灾害预警仍应压过网络通知
                weather.Emit(new IslandActivity
                {
                    Id = "weather:alert:1",
                    ProviderId = "weather",
                    Priority = ActivityPriority.Critical,
                    Title = "暴雨橙色",
                    AutoDismissAfter = TimeSpan.FromSeconds(10),
                    WantsMainSlot = true,
                });
                var yieldedToCritical = scheduler.Peek()?.Id == "weather:alert:1";

                var ok = tookMain && keptOverMedia && yieldedToCritical;
                return (ok, $"tookMain={tookMain}, keptOverMedia={keptOverMedia}, yieldedCritical={yieldedToCritical}");
            }
            finally
            {
                scheduler.StopAll();
            }
        });

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private static void WaitUntil(Func<bool> predicate, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (!predicate() && sw.ElapsedMilliseconds < timeoutMs)
        {
            Thread.Sleep(10);
        }
    }

    private sealed class StubProvider(string id) : IIslandProvider
    {
        public string Id { get; } = id;
        public event Action<IslandActivity?>? ActivityChanged;
        public Task StartAsync() => Task.CompletedTask;
        public void Stop() { }
        public void Emit(IslandActivity? activity) => ActivityChanged?.Invoke(activity);
    }
}
