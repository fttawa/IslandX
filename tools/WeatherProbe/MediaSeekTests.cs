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

        RunCase("4. STA WPF：进度条 Seek 权限、弹簧滑行/直跳、悬停柔光与切歌/收起取消护栏", () =>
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

                    // 切换到可 Seek 媒体活动：正常播放刷新直接 SnapTo（不走弹簧、常态柔光完全透明）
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
                    var idleSnapOk = !win.IsProgressAnimating
                        && Math.Abs(win.ProgressDisplayCurrent - 0.2) < 1e-9
                        && Math.Abs(win.ProgressDisplayTarget - 0.2) < 1e-9
                        && win.ProgressGlowOpacity < 0.001;

                    // 正常播放推进：直接 SnapTo 到新进度，不触发弹簧滑行
                    scheduler.Pin("media", media with { Progress = 0.28 });
                    WpfTestHost.PumpUntil(() => Math.Abs(win.ProgressDisplayCurrent - 0.28) < 1e-9, 1500);
                    var playbackSnapOk = !win.IsProgressAnimating
                        && Math.Abs(win.ProgressDisplayCurrent - 0.28) < 1e-9
                        && Math.Abs(win.ProgressDisplayTarget - 0.28) < 1e-9
                        && win.ProgressGlowOpacity < 0.001;

                    // 点击提交：进入平滑弹簧滑行，目标 0.75；滑行期间播放刷新不打断；停稳后摘除渲染循环回零 CPU，且新进度直接 SnapTo 不二次滑动
                    var clickBegan = win.BeginSeekAt(0.75)
                        && win.IsSeeking
                        && !win.IsAutoCollapsePending
                        && win.IsProgressAnimating
                        && Math.Abs(win.ProgressDisplayTarget - 0.75) < 1e-9;
                    var clickCommitted = win.CommitSeekAt(0.75)
                        && !win.IsSeeking
                        && win.IsProgressAnimating
                        && Math.Abs(win.ProgressDisplayTarget - 0.75) < 1e-9
                        && seekCalls.Count == 1
                        && Math.Abs(seekCalls[0] - 0.75) < 1e-9
                        && win.CurrentVisualState == IslandVisualState.Expanded;

                    // 滑行中途来一条旧进度的播放刷新：不得打断滑行或把目标拉回旧值
                    scheduler.Pin("media", media with { Progress = 0.29 });
                    WpfTestHost.PumpUntil(() => win.ProgressDisplayCurrent > 0.30 || !win.IsProgressAnimating, 200);
                    var midGlideProtected = win.IsProgressAnimating
                        && Math.Abs(win.ProgressDisplayTarget - 0.75) < 1e-9;

                    WpfTestHost.PumpUntil(() => !win.IsProgressAnimating && win.IsProgressSpringsAtRest && !win.IsRenderHooked, 2500);
                    var clickSettledOk = !win.IsProgressAnimating
                        && win.IsProgressSpringsAtRest
                        && !win.IsRenderHooked
                        && Math.Abs(win.ProgressDisplayCurrent - 0.75) < 1e-9
                        && win.ProgressGlowOpacity < 0.001;

                    scheduler.Pin("media", media with { Progress = 0.76 });
                    WpfTestHost.PumpUntil(() => Math.Abs(win.ProgressDisplayCurrent - 0.76) < 1e-9, 1500);
                    var noSecondSlideOk = !win.IsProgressAnimating
                        && Math.Abs(win.ProgressDisplayCurrent - 0.76) < 1e-9
                        && Math.Abs(win.ProgressDisplayTarget - 0.76) < 1e-9;

                    // 拖拽过程中柔光随 _progressHover 平滑淡入，提交并停稳后自动回到透明且摘除渲染循环
                    var dragBegan = win.BeginSeekAt(0.25) && win.IsSeeking && !win.IsAutoCollapsePending;
                    win.UpdateSeekAt(0.60);
                    WpfTestHost.PumpUntil(() => win.ProgressGlowOpacity > 0.5, 1500);
                    var glowFadedIn = win.IsSeeking && win.ProgressGlowOpacity > 0.5;
                    var dragCommitted = win.CommitSeekAt(0.65)
                        && !win.IsSeeking
                        && seekCalls.Count == 2
                        && Math.Abs(seekCalls[1] - 0.65) < 1e-9
                        && win.CurrentVisualState == IslandVisualState.Expanded;
                    WpfTestHost.PumpUntil(() => !win.IsProgressAnimating && win.IsProgressSpringsAtRest && !win.IsRenderHooked, 2500);
                    var glowSettledOff = win.IsProgressSpringsAtRest
                        && !win.IsRenderHooked
                        && Math.Abs(win.ProgressDisplayCurrent - 0.65) < 1e-9
                        && win.ProgressGlowOpacity < 0.001;

                    // 滑行途中切新歌：立刻取消滑行并直接贴合新歌进度，不从旧歌倒滑
                    var switchTrackStart = win.BeginSeekAt(0.85)
                        && win.CommitSeekAt(0.85)
                        && win.IsProgressAnimating;
                    var nextTrack = media with { Title = "Next Track", Progress = 0.05 };
                    scheduler.Pin("media", nextTrack);
                    WpfTestHost.PumpUntil(
                        () => !win.IsProgressAnimating && Math.Abs(win.ProgressDisplayCurrent - 0.05) < 1e-9,
                        1500);
                    var switchTrackSnapped = switchTrackStart
                        && !win.IsProgressAnimating
                        && Math.Abs(win.ProgressDisplayCurrent - 0.05) < 1e-9
                        && Math.Abs(win.ProgressDisplayTarget - 0.05) < 1e-9;

                    // 拖拽途中切换到不支持 Seek 的活动（仍在展开态）：自动中止拖拽且不再可拖，不补发 OnSeek
                    var cancelOnSwitch = win.BeginSeekAt(0.4) && win.IsSeeking;
                    scheduler.Pin("clock", clock);
                    WpfTestHost.PumpUntil(() => !win.IsProgressSeekable && !win.IsSeeking, 1500);
                    var stoppedBySwitch = cancelOnSwitch
                        && !win.IsSeeking
                        && !win.IsProgressAnimating
                        && !win.BeginSeekAt(0.5)
                        && seekCalls.Count == 3;

                    // 切回媒体并在拖拽途中收起卡片：自动中止拖拽并回到胶囊态
                    scheduler.Pin("media", media);
                    WpfTestHost.PumpUntil(() => win.IsProgressSeekable, 1500);
                    var cancelOnCollapse = win.BeginSeekAt(0.8) && win.IsSeeking;
                    win.Collapse();
                    var collapsedCleanly = cancelOnCollapse
                        && !win.IsSeeking
                        && !win.IsProgressAnimating
                        && win.CurrentVisualState == IslandVisualState.Pill
                        && seekCalls.Count == 3;

                    win.Close();
                    closed = true;

                    var ok = clockRejected && expandedOk && idleSnapOk && playbackSnapOk
                        && clickBegan && clickCommitted && midGlideProtected && clickSettledOk && noSecondSlideOk
                        && dragBegan && glowFadedIn && dragCommitted && glowSettledOff
                        && switchTrackSnapped && stoppedBySwitch && collapsedCleanly;
                    return (ok,
                        $"clkRej={clockRejected}, exp={expandedOk}, idle={idleSnapOk}, play={playbackSnapOk}, "
                        + $"clkBeg={clickBegan}, clkCmt={clickCommitted}, midProt={midGlideProtected}, clkSet={clickSettledOk}, no2nd={noSecondSlideOk}, "
                        + $"drgBeg={dragBegan}, glowIn={glowFadedIn}, drgCmt={dragCommitted}, glowOff={glowSettledOff}, "
                        + $"nextTrk={switchTrackSnapped}, sw={stoppedBySwitch}, col={collapsedCleanly}");
                }
                finally
                {
                    if (!closed) win.Close();
                }
            }));

        RunCase("5. 进度条弹簧手感仿真：点击轻过冲柔和滑行、拖拽跟手低延迟且停手无过冲", () =>
        {
            const double dt = 1.0 / 240.0;

            // 点击手感：0.2 -> 0.75，应有 1%–4% 轻微过冲、95% 到位 < 250ms 且最终静止
            var click = new SpringValue(0.2, IslandWindow.ProgressClickStiffness, IslandWindow.ProgressClickDamping)
            {
                RestScale = IslandWindow.ProgressDisplayRestScale,
            };
            click.SetTarget(0.75);
            for (var i = 0; i < 480 && !click.IsAtRest; i++)
                click.Update(dt);

            var clickOk = click.PeakOvershoot is > 0.01 and < 0.04
                && click.SettleMs is > 0 and < 250
                && click.IsAtRest
                && Math.Abs(click.Current - 0.75) < 1e-9;

            // 拖拽手感：0.1 -> 0.6 匀速扫过 1s，稳态跟手延迟 < 80ms；停手后 0 过冲并静止
            var drag = new SpringValue(0.1, IslandWindow.ProgressDragStiffness, IslandWindow.ProgressDragDamping)
            {
                RestScale = IslandWindow.ProgressDisplayRestScale,
            };
            const double speed = 0.5;
            var maxLagMs = 0.0;
            for (var i = 1; i <= 240; i++)
            {
                var t = i * dt;
                var target = 0.1 + (speed * t);
                drag.SetTarget(target);
                drag.Update(dt);

                if (t >= 0.5)
                {
                    var lagMs = (target - drag.Current) / speed * 1000;
                    if (lagMs > maxLagMs) maxLagMs = lagMs;
                }
            }

            var maxAfterStop = drag.Current;
            for (var i = 0; i < 240 && !drag.IsAtRest; i++)
            {
                drag.Update(dt);
                if (drag.Current > maxAfterStop) maxAfterStop = drag.Current;
            }

            var dragOvershoot = Math.Max(0, maxAfterStop - 0.6);
            var dragOk = maxLagMs is > 0 and < 80
                && dragOvershoot < 1e-4
                && drag.IsAtRest
                && Math.Abs(drag.Current - 0.6) < 1e-9;

            var ok = clickOk && dragOk;
            return (ok,
                $"clickOk={clickOk}(os={click.PeakOvershoot:P2}, settle={click.SettleMs:F1}ms, rest={click.IsAtRest}), "
                + $"dragOk={dragOk}(lag={maxLagMs:F1}ms, os={dragOvershoot:F5}, rest={drag.IsAtRest})");
        });

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }
}
