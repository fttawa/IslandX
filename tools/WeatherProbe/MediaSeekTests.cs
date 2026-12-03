using IslandX;
using IslandX.Contracts;
using IslandX.Core;
using IslandX.Providers;

namespace WeatherProbe;

internal static class MediaSeekTests
{
    public static bool Run()
    {
        Console.WriteLine("=== 媒体进度条 Seek 自检（ComputeSeekPosition / ResolveOptimisticPosition / STA 交互护栏）===");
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

        RunCase("1. MediaSessionProvider.ComputeSeekPosition 正常与异常边界安全钳位", () =>
        {
            var dur = TimeSpan.FromSeconds(200);
            var mid = MediaSessionProvider.ComputeSeekPosition(0.5, dur) == TimeSpan.FromSeconds(100);
            var neg = MediaSessionProvider.ComputeSeekPosition(-0.3, dur) == TimeSpan.Zero;
            var over = MediaSessionProvider.ComputeSeekPosition(1.8, dur) == dur;
            var nan = MediaSessionProvider.ComputeSeekPosition(double.NaN, dur) == TimeSpan.Zero;
            var inf = MediaSessionProvider.ComputeSeekPosition(double.PositiveInfinity, dur) == TimeSpan.Zero;
            var zeroDur = MediaSessionProvider.ComputeSeekPosition(0.5, TimeSpan.Zero) == TimeSpan.Zero;

            var ok = mid && neg && over && nan && inf && zeroDur;
            return (ok, $"mid={mid}, neg={neg}, over={over}, nan={nan}, inf={inf}, zero={zeroDur}");
        });

        RunCase("2. MediaSessionProvider.ResolveOptimisticPosition 播放外推、暂停稳停、刷新解除与 TTL 过期", () =>
        {
            var dur = TimeSpan.FromSeconds(180);
            var target = TimeSpan.FromSeconds(120);
            var baseRaw = TimeSpan.FromSeconds(20);
            var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            const long created = 10_000;

            // SMTC 尚未更新且处于播放态：应按经过时间顺滑前进并自动钳位到时长上限
            var playingAdvance = MediaSessionProvider.ResolveOptimisticPosition(
                target, dur, baseRaw, t0, created,
                currentRaw: baseRaw, currentUpdatedAt: t0,
                isPlaying: true, nowTickMs: created + 800);
            var advanceOk = playingAdvance == TimeSpan.FromMilliseconds(120_800);

            // 暂停态下：应停在目标位置不前移
            var pausedStay = MediaSessionProvider.ResolveOptimisticPosition(
                target, dur, baseRaw, t0, created,
                currentRaw: baseRaw, currentUpdatedAt: t0,
                isPlaying: false, nowTickMs: created + 800);
            var pauseOk = pausedStay == target;

            // 接近尾声超过总时长时应钳位在 duration
            var clampedEnd = MediaSessionProvider.ResolveOptimisticPosition(
                TimeSpan.FromSeconds(179), dur, baseRaw, t0, created,
                currentRaw: baseRaw, currentUpdatedAt: t0,
                isPlaying: true, nowTickMs: created + 2000);
            var endOk = clampedEnd == dur;

            // 播放器回报新时间戳且靠近目标位置：提前交还真值（返回 null）
            var releasedOnTarget = MediaSessionProvider.ResolveOptimisticPosition(
                target, dur, baseRaw, t0, created,
                currentRaw: TimeSpan.FromSeconds(120.5), currentUpdatedAt: t0.AddSeconds(1),
                isPlaying: true, nowTickMs: created + 400) is null;

            // 超过 2500ms TTL：自动过期交还真值
            var expired = MediaSessionProvider.ResolveOptimisticPosition(
                target, dur, baseRaw, t0, created,
                currentRaw: baseRaw, currentUpdatedAt: t0,
                isPlaying: true, nowTickMs: created + 2500) is null;

            var ok = advanceOk && pauseOk && endOk && releasedOnTarget && expired;
            return (ok, $"adv={advanceOk}, pause={pauseOk}, end={endOk}, rel={releasedOnTarget}, exp={expired}");
        });

        RunCase("3. IslandWindow.ComputeProgressFraction 坐标边界钳位", () =>
        {
            var left = IslandWindow.ComputeProgressFraction(-20, 200) == 0;
            var mid = Math.Abs(IslandWindow.ComputeProgressFraction(100, 200) - 0.5) < 1e-9;
            var right = IslandWindow.ComputeProgressFraction(260, 200) == 1;
            var zeroWidth = IslandWindow.ComputeProgressFraction(50, 0) == 0;
            var nanPtr = IslandWindow.ComputeProgressFraction(double.NaN, 200) == 0;

            var ok = left && mid && right && zeroWidth && nanPtr;
            return (ok, $"left={left}, mid={mid}, right={right}, zero={zeroWidth}, nan={nanPtr}");
        });

        RunCase("4. STA WPF：进度条 Seek 状态权限、拖拽提交与切歌/收起取消护栏", () =>
            WpfTestHost.Run(() =>
            {
                var win = new IslandWindow();
                var closed = false;
                try
                {
                    var seekCalls = new List<double>();
                    win.OnSeek = f =>
                    {
                        seekCalls.Add(f);
                        return Task.CompletedTask;
                    };

                    var scheduler = new ActivityScheduler();
                    win.BindScheduler(scheduler);

                    // 时钟活动（CanSeek = false）：即便处于展开态也不可点、不可拖
                    var clock = new IslandActivity
                    {
                        Id = "clock:now",
                        ProviderId = "clock",
                        Priority = ActivityPriority.Low,
                        Title = "14:00",
                        Progress = 0.3,
                        CanSeek = false,
                    };
                    scheduler.Pin("clock", clock);
                    WpfTestHost.PumpUntil(() => win.CurrentVisualState == IslandVisualState.Pill, 1500);
                    win.ToggleExpanded();
                    var clockRejected = win.CurrentVisualState == IslandVisualState.Expanded
                        && !win.IsProgressSeekable
                        && !win.BeginSeekAt(0.5)
                        && !win.IsSeeking
                        && seekCalls.Count == 0;

                    // 切换到可 Seek 媒体活动：展开完成后进度条变为可交互，拖拽期间停止自动收起，提交后触发 OnSeek 且保持展开态
                    var media = new IslandActivity
                    {
                        Id = "media:current",
                        ProviderId = "media",
                        Priority = ActivityPriority.Normal,
                        Title = "Test Track",
                        Subtitle = "Tester",
                        Progress = 0.2,
                        CanSeek = true,
                        HasTransportControls = true,
                        IsPlaying = true,
                    };
                    scheduler.Pin("media", media);
                    WpfTestHost.PumpUntil(() => win.IsProgressSeekable, 1500);

                    var expandedOk = win.CurrentVisualState == IslandVisualState.Expanded && win.IsProgressSeekable;

                    var began = win.BeginSeekAt(0.25) && win.IsSeeking && !win.IsAutoCollapsePending;
                    win.UpdateSeekAt(0.60);
                    var stillSeeking = win.IsSeeking;
                    var committed = win.CommitSeekAt(0.65)
                        && !win.IsSeeking
                        && seekCalls.Count == 1
                        && Math.Abs(seekCalls[0] - 0.65) < 1e-9
                        && win.CurrentVisualState == IslandVisualState.Expanded;

                    // 拖拽途中切换到不支持 Seek 的活动（仍在展开态）：自动中止拖拽且不再可拖，不补发 OnSeek
                    var cancelOnSwitch = win.BeginSeekAt(0.4) && win.IsSeeking;
                    scheduler.Pin("clock", clock);
                    WpfTestHost.PumpUntil(() => !win.IsProgressSeekable && !win.IsSeeking, 1500);
                    var stoppedBySwitch = cancelOnSwitch
                        && !win.IsSeeking
                        && !win.BeginSeekAt(0.5)
                        && seekCalls.Count == 1;

                    // 切回媒体并在拖拽途中收起卡片：自动中止拖拽并回到胶囊态
                    scheduler.Pin("media", media);
                    WpfTestHost.PumpUntil(() => win.IsProgressSeekable, 1500);
                    var cancelOnCollapse = win.BeginSeekAt(0.8) && win.IsSeeking;
                    win.Collapse();
                    var collapsedCleanly = cancelOnCollapse
                        && !win.IsSeeking
                        && win.CurrentVisualState == IslandVisualState.Pill
                        && seekCalls.Count == 1;

                    win.Close();
                    closed = true;

                    var ok = clockRejected && expandedOk && began && stillSeeking
                        && committed && stoppedBySwitch && collapsedCleanly;
                    return (ok,
                        $"clkRej={clockRejected}, exp={expandedOk}, beg={began}, upd={stillSeeking}, cmt={committed}, sw={stoppedBySwitch}, col={collapsedCleanly}");
                }
                finally
                {
                    if (!closed) win.Close();
                }
            }));

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }
}
