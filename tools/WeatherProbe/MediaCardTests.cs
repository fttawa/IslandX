using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using IslandX;
using IslandX.Contracts;
using IslandX.Core;

namespace WeatherProbe;

internal static class MediaCardTests
{
    public static bool Run(string? screenshotDirectory = null)
    {
        Console.WriteLine("=== 音乐展开卡自检（左大封面双栏 / 两行标题 / 弹性进度条 / 防遮挡 / 零回归）===");
        var result = WpfTestHost.Run(() =>
        {
            var win = new IslandWindow();
            try
            {
                var scheduler = new ActivityScheduler();
                win.BindScheduler(scheduler);

                var cover = BuildSampleArtwork();
                var card = new IslandActivity
                {
                    Id = "media:current",
                    ProviderId = "media",
                    Title = "Midnight City",
                    Subtitle = "M83 · Hurry Up, We're Dreaming",
                    Glyph = "\uE8D6",
                    Artwork = cover,
                    Progress = 84.0 / 228,
                    ProgressDuration = TimeSpan.FromSeconds(228),
                    HasTransportControls = true,
                    CanSeek = true,
                    IsPlaying = true,
                };

                scheduler.Pin("media", card);
                WpfTestHost.PumpUntil(() => win.ExpandedTitle.Text == card.Title, 1500);
                win.ToggleExpanded();
                WpfTestHost.PumpUntil(() => !win.IsRenderHooked, 2500);

                win.IslandBody.Measure(new Size(560, 140));
                win.IslandBody.Arrange(new Rect(0, 0, 560, 140));
                win.IslandBody.UpdateLayout();

                var failures = new List<string>();
                void Check(bool ok, string name)
                {
                    Console.WriteLine($"  {(ok ? "✓" : "✗")} {name}");
                    if (!ok) failures.Add(name);
                }

                Rect Bounds(FrameworkElement element) => element.TransformToAncestor(win.ExpandedContent)
                    .TransformBounds(new Rect(element.RenderSize));

                void Shot(string name)
                {
                    if (screenshotDirectory is null) return;
                    Directory.CreateDirectory(screenshotDirectory);
                    var bitmap = new RenderTargetBitmap(1120, 280, 192, 192, PixelFormats.Pbgra32);
                    bitmap.Render(win.IslandBody);
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file = File.Create(Path.Combine(screenshotDirectory, name + ".png"));
                    png.Save(file);
                }

                // 1. 左侧 88×88 大封面双栏与静态树
                var artBounds = Bounds(win.ExpandedArt);
                var infoBounds = Bounds(win.ExpandedInfo);
                var initialInfoParent = win.ExpandedInfo.Parent;
                var initialProgressParent = win.ProgressHitTarget.Parent;

                Check(win.ExpandedArt.Width == 88 && win.ExpandedArt.Height == 88
                    && artBounds.Top >= 25.5 && artBounds.Bottom <= 114.5
                    && artBounds.Right <= infoBounds.Left - 15.5,
                    $"左侧 88×88 大封面居中且与右栏保持 16px 间距 (art={artBounds}, info={infoBounds})");

                Check(win.ExpandedContent.Width is >= 420 and <= 480
                    && win.ProgressTrack.ActualWidth >= 270,
                    $"音乐卡片自适应宽度合理且进度条铺满右栏 (cardW={win.ExpandedContent.Width}, trackW={win.ProgressTrack.ActualWidth:F1})");

                Check(Math.Abs((win.ProgressFill.Width / win.ProgressTrack.ActualWidth) - (84.0 / 228)) < 0.002,
                    "首帧布局立即画出真实进度比例");

                Check(win.MediaElapsedText.Text == "1:24" && win.MediaRemainingText.Text == "-2:24",
                    $"真实总时长换算已播/剩余时间准确 ({win.MediaElapsedText.Text} / {win.MediaRemainingText.Text})");

                Shot("media-short");

                // 2. 两行自然换行（英文长标题 / 中文长标题 / 240 个连续宽字符）与上下呼吸留白
                var titleIndex = 0;
                foreach (var title in new[]
                {
                    "A Very Long Song Title That Wraps Naturally Across Two Lines — Live Session",
                    "这是一首歌名很长很长的歌曲现场特别演奏版本而且需要完整的两行显示",
                    new string('W', 240),
                })
                {
                    scheduler.Pin("media", card with { Title = title });
                    WpfTestHost.PumpUntil(() => win.ExpandedTitle.Text == title, 1500);
                    WpfTestHost.PumpUntil(() => !win.IsRenderHooked, 2500);
                    win.IslandBody.UpdateLayout();

                    var titleRect = Bounds(win.ExpandedTitle);
                    var subRect = Bounds(win.ExpandedSubtitle);
                    var trackRect = Bounds(win.ProgressTrack);
                    var ctrlRect = Bounds(win.MediaControlsRow);
                    var colRect = Bounds(win.ExpandedInfo);
                    var leftArt = Bounds(win.ExpandedArt);

                    Check(win.ExpandedTitle.TextWrapping == TextWrapping.Wrap
                        && Equals(win.ExpandedTitle.ToolTip, title)
                        && titleRect.Height is > 19 and <= 36.5
                        && titleRect.Bottom <= subRect.Top + 0.1
                        && subRect.Bottom <= trackRect.Top - 10
                        && trackRect.Bottom <= ctrlRect.Top - 5
                        && colRect.Top >= 10 && colRect.Bottom <= 130
                        && leftArt.Width == 88 && leftArt.Right <= colRect.Left - 15.5,
                        $"两行歌名无重叠且留白充足 ({title[..Math.Min(12, title.Length)]}…): col=[{colRect.Top:F1}..{colRect.Bottom:F1}], titleH={titleRect.Height:F1}");

                    Shot($"media-title-{++titleIndex}");
                }

                // 切回短歌名用于纯悬停与拖拽几何验证（带较长歌手名专门检验防遮挡）
                scheduler.Pin("media", card);
                WpfTestHost.PumpUntil(() => win.ExpandedTitle.Text == card.Title, 1500);
                WpfTestHost.PumpUntil(() => !win.IsRenderHooked, 2500);
                win.IslandBody.UpdateLayout();

                // 3. 纯悬停态：ghost 预览、滑块弹至 1×、柔光淡入、悬停时间提示不遮挡歌手且不改动已播时间
                win.SetProgressHoverState(true, 0.72);
                WpfTestHost.PumpUntil(() => !win.IsRenderHooked && win.IsProgressSpringsAtRest, 2000);
                win.IslandBody.UpdateLayout();

                var hoverSubBounds = Bounds(win.ExpandedSubtitle);
                var hoverTipBounds = Bounds(win.ProgressTip);
                var hoverTrackBounds = Bounds(win.ProgressTrack);
                var hoverThumbBounds = Bounds(win.ProgressThumb);
                var hoverTrackCenterY = (hoverTrackBounds.Top + hoverTrackBounds.Bottom) / 2;
                var hoverThumbHalfH = (win.ProgressThumb.Height * win.ProgressThumbScale.ScaleY) / 2;
                var hoverThumbTopY = hoverTrackCenterY - hoverThumbHalfH;

                Check(win.ProgressGhost.Opacity > 0.95
                    && Math.Abs((win.ProgressGhost.Width / win.ProgressTrack.ActualWidth) - 0.72) < 0.01
                    && win.ProgressGlowOpacity > 0.95
                    && win.ProgressTrackScale.ScaleY > 1.55
                    && win.ProgressThumbScale.ScaleX is > 0.95 and < 1.05
                    && win.ProgressTipText.Text == "2:44"
                    && win.MediaElapsedText.Text == "1:24",
                    $"纯悬停态 ghost/柔光/滑块/预览时间正常 (scaleY={win.ProgressTrackScale.ScaleY:F2}, thumb={win.ProgressThumbScale.ScaleX:F2}, tip={win.ProgressTipText.Text})");

                Check(hoverTipBounds.Top >= hoverSubBounds.Bottom - 0.1
                    && hoverTipBounds.Bottom <= hoverThumbTopY + 0.5
                    && hoverTipBounds.Left >= hoverTrackBounds.Left - 0.1
                    && hoverTipBounds.Right <= hoverTrackBounds.Right + 0.1,
                    $"悬停气泡与歌手行/滑块零重叠且不越界 (subB={hoverSubBounds.Bottom:F1}, tip=[{hoverTipBounds.Top:F1}..{hoverTipBounds.Bottom:F1}], thumbTop={hoverThumbTopY:F1})");

                Shot("media-hover");

                // 4. 主动拖拽态：按压放大 1.18×、速度拉伸克制（非大扁饼）、实时更新已播/剩余、气泡防遮挡
                Check(win.BeginSeekAt(0.20), "开始拖拽 Seek");
                win.UpdateSeekAt(0.75);
                var peakAspect = 1.0;
                WpfTestHost.PumpUntil(() =>
                {
                    if (win.ProgressThumbScale.ScaleY > 0.1)
                    {
                        var ratio = win.ProgressThumbScale.ScaleX / win.ProgressThumbScale.ScaleY;
                        if (ratio > peakAspect) peakAspect = ratio;
                    }

                    return win.IsProgressSpringsAtRest && !win.IsRenderHooked;
                }, 2000);
                win.IslandBody.UpdateLayout();

                var dragSubBounds = Bounds(win.ExpandedSubtitle);
                var dragTipBounds = Bounds(win.ProgressTip);
                var dragTrackBounds = Bounds(win.ProgressTrack);
                var dragCtrlBounds = Bounds(win.MediaControlsRow);
                var dragTrackCenterY = (dragTrackBounds.Top + dragTrackBounds.Bottom) / 2;
                var dragThumbHalfH = (win.ProgressThumb.Height * win.ProgressThumbScale.ScaleY) / 2;

                Check(peakAspect <= 1.65
                    && win.ProgressThumbScale.ScaleX is > 1.15 and < 1.25
                    && win.ProgressGhost.Opacity < 0.01
                    && win.MediaElapsedText.Text == "2:51"
                    && win.MediaRemainingText.Text == "-0:57"
                    && win.ProgressTipText.Text == "2:51",
                    $"拖拽按压滑块克制拉伸且实时更新时间 (peakAspect={peakAspect:F2}, thumbX={win.ProgressThumbScale.ScaleX:F2}, {win.MediaElapsedText.Text}/{win.MediaRemainingText.Text})");

                Check(dragTipBounds.Top >= dragSubBounds.Bottom - 0.1
                    && dragTipBounds.Bottom <= (dragTrackCenterY - dragThumbHalfH) + 0.5
                    && (dragTrackCenterY + dragThumbHalfH) <= dragCtrlBounds.Top + 0.1,
                    $"拖拽态气泡、滑块与歌手/按钮行零重叠 (subB={dragSubBounds.Bottom:F1}, tip=[{dragTipBounds.Top:F1}..{dragTipBounds.Bottom:F1}], thumb=[{dragTrackCenterY - dragThumbHalfH:F1}..{dragTrackCenterY + dragThumbHalfH:F1}], ctrlT={dragCtrlBounds.Top:F1})");

                Shot("media-drag");

                // 端点 0% 与 100% 边界钳位
                foreach (var (fraction, expectedElapsed, expectedRem) in new[]
                {
                    (0.0, "0:00", "-3:48"),
                    (1.0, "3:48", "-0:00"),
                })
                {
                    win.UpdateSeekAt(fraction);
                    WpfTestHost.PumpUntil(() => Math.Abs(win.ProgressDisplayCurrent - fraction) < 0.001, 1500);
                    win.IslandBody.UpdateLayout();
                    var tipRect = Bounds(win.ProgressTip);
                    var trackRect = Bounds(win.ProgressTrack);
                    Check(win.ProgressFill.Width >= 0 && win.ProgressFill.Width <= win.ProgressTrack.ActualWidth
                        && tipRect.Left >= trackRect.Left - 0.1
                        && tipRect.Right <= trackRect.Right + 0.1
                        && win.MediaElapsedText.Text == expectedElapsed
                        && win.MediaRemainingText.Text == expectedRem,
                        $"端点 {fraction:P0} 填充与气泡均不出界且时间精确 ({win.MediaElapsedText.Text} / {win.MediaRemainingText.Text})");
                }

                // 5. 动画期零每帧布局验证（悬停退场滑块缩回阶段纯走 RenderTransform）
                win.CommitSeekAt(0.5);
                WpfTestHost.PumpUntil(() => !win.IsRenderHooked && win.IsProgressSpringsAtRest, 2500);
                win.SetProgressHoverState(false, 0.5);
                var layoutPasses = 0;
                EventHandler onLayout = (_, _) => layoutPasses++;
                win.ExpandedLayout.LayoutUpdated += onLayout;
                try
                {
                    WpfTestHost.PumpUntil(() => !win.IsRenderHooked && win.IsProgressSpringsAtRest, 2000);
                }
                finally
                {
                    win.ExpandedLayout.LayoutUpdated -= onLayout;
                }

                // 离开悬停仅允许至多 1 次清空 ghost 宽度的布局更新，绝不逐帧触发布局
                Check(layoutPasses <= 2 && win.IsProgressSpringsAtRest && !win.IsRenderHooked,
                    $"悬停退场动画零逐帧布局且停稳摘除渲染循环 (layoutPasses={layoutPasses})");

                // 收起取消并彻底停稳
                win.BeginSeekAt(0.8);
                win.Collapse();
                WpfTestHost.PumpUntil(() => !win.IsRenderHooked, 2500);
                Check(!win.IsSeeking && win.IsProgressSpringsAtRest && !win.IsRenderHooked
                    && win.ProgressThumbScale.ScaleX < 0.001,
                    "收起立即取消拖拽且所有弹簧归零停渲染");

                // 6. 超过一小时曲目时间格式化、未知时长、只读媒体与无进度条降级
                scheduler.Pin("media", card with { Progress = 1.0, ProgressDuration = TimeSpan.FromSeconds(4502) });
                win.ToggleExpanded();
                WpfTestHost.PumpUntil(() => win.MediaElapsedText.Text == "1:15:02" && !win.IsRenderHooked, 2500);
                Check(win.MediaElapsedText.Text == "1:15:02" && win.MediaRemainingText.Text == "-0:00",
                    "超一小时音频自动切换 H:MM:SS 格式");

                scheduler.Pin("media", card with { ProgressDuration = null });
                WpfTestHost.PumpUntil(() => win.MediaElapsedText.Visibility == Visibility.Collapsed, 1500);
                Check(win.MediaElapsedText.Visibility == Visibility.Collapsed && win.ProgressTip.Opacity == 0,
                    "未知时长隐藏时间栏与气泡，绝不编造时间");

                scheduler.Pin("media", card with { CanSeek = false });
                WpfTestHost.PumpUntil(() => !win.IsProgressSeekable, 1500);
                Check(!win.BeginSeekAt(0.5) && !win.IsSeeking, "只读媒体拒绝发起 Seek");

                scheduler.Pin("media", card with { Progress = null, ProgressDuration = null, CanSeek = false });
                WpfTestHost.PumpUntil(() => win.ProgressHitTarget.Visibility == Visibility.Collapsed, 1500);
                WpfTestHost.PumpUntil(() => !win.IsRenderHooked, 2500);
                win.IslandBody.UpdateLayout();
                Check(win.ProgressHitTarget.Visibility == Visibility.Collapsed
                    && win.ProgressFill.Width == 0
                    && win.TransportPanel.HorizontalAlignment == HorizontalAlignment.Left,
                    "无进度条媒体隐藏轨道、清空残留填充且按钮回归左对齐");
                Shot("media-no-progress");

                // 7. 非音乐卡零回归 + 验证全程无动态拆装可视树
                scheduler.Pin("clock", new IslandActivity
                {
                    Id = "clock:now",
                    ProviderId = "clock",
                    Title = "14:00",
                    Subtitle = "12月4日 星期五",
                    Progress = 0.4,
                });
                WpfTestHost.PumpUntil(() => win.ExpandedTitle.Text == "14:00", 1500);
                WpfTestHost.PumpUntil(() => !win.IsRenderHooked, 2500);
                win.IslandBody.UpdateLayout();

                Check(!win.IsProgressSeekable
                    && win.ExpandedTitle.FontSize == 17
                    && win.ExpandedTitle.TextWrapping == TextWrapping.NoWrap
                    && win.ExpandedArt.Width == 88 && win.ExpandedArt.Height == 88
                    && win.ProgressTrack.Height == 3
                    && win.MediaControlsRow.Visibility == Visibility.Collapsed
                    && ReferenceEquals(win.ExpandedInfo.Parent, initialInfoParent)
                    && ReferenceEquals(win.ProgressHitTarget.Parent, initialProgressParent),
                    "非音乐卡保持原版布局零回归且全程未拆装可视树");
                Shot("clock-regression");

                return (failures.Count == 0, string.Join("; ", failures));
            }
            finally
            {
                win.Close();
            }
        }, 30_000);

        Console.WriteLine(result.Ok ? "  音乐展开卡自检全部通过" : "  音乐展开卡自检失败: " + result.Detail);
        return result.Ok;
    }

    private static BitmapSource BuildSampleArtwork()
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var bg = new LinearGradientBrush(
                Color.FromRgb(0x3B, 0x1D, 0x6A),
                Color.FromRgb(0xE8, 0x5D, 0x75),
                new Point(0, 0),
                new Point(1, 1));
            dc.DrawRectangle(bg, null, new Rect(0, 0, 176, 176));

            var glow = new RadialGradientBrush(
                Color.FromArgb(0xB8, 0xFF, 0xD2, 0x7D),
                Color.FromArgb(0x00, 0xFF, 0xD2, 0x7D));
            dc.DrawEllipse(glow, null, new Point(118, 60), 62, 62);

            var hill = new SolidColorBrush(Color.FromArgb(0xCC, 0x12, 0x11, 0x24));
            dc.DrawRectangle(hill, null, new Rect(0, 118, 176, 58));

            var disc = new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
            dc.DrawEllipse(null, new Pen(disc, 2), new Point(88, 88), 54, 54);
        }

        var bitmap = new RenderTargetBitmap(176, 176, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }
}
