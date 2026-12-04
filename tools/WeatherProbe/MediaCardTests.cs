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
        Console.WriteLine("=== 音乐展开卡自检（MD3/HIG 数值对齐 · 左大封面双栏 · 两行标题 · 精简进度反馈 · 零回归）===");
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

                win.IslandBody.Measure(new Size(560, 176));
                win.IslandBody.Arrange(new Rect(0, 0, 560, 176));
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
                    var bitmap = new RenderTargetBitmap(1120, 352, 192, 192, PixelFormats.Pbgra32);
                    bitmap.Render(win.IslandBody);
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file = File.Create(Path.Combine(screenshotDirectory, name + ".png"));
                    png.Save(file);
                }

                // 1. 左侧 88×88 大封面 + 右栏 MD3/HIG 规范（40px 命中 / 34px 按钮 / 16px 图标 / ≥11pt 时间 / #4DFFFFFF 轨道）
                var artBounds = Bounds(win.ExpandedArt);
                var infoBounds = Bounds(win.ExpandedInfo);
                var trackBounds = Bounds(win.ProgressTrack);
                var timeBounds = Bounds(win.MediaTimeRow);
                var btnBounds = Bounds(win.TransportPanel);
                var initialInfoParent = win.ExpandedInfo.Parent;
                var initialProgressParent = win.ProgressHitTarget.Parent;

                var playCircle = (Border)win.PlayButton.Child;
                var trackBrush = (SolidColorBrush)win.ProgressTrack.Background;

                Check(win.ExpandedArt.Width == 88 && win.ExpandedArt.Height == 88
                    && artBounds.Right <= infoBounds.Left - 15.5,
                    $"左侧 88×88 大封面与右栏保持 16px 间距 (art={artBounds}, info={infoBounds})");

                Check(win.PlayButton.ActualWidth >= 40 && win.PlayButton.ActualHeight >= 40
                    && playCircle.Width == 34 && playCircle.Height == 34
                    && win.PlayPauseGlyph.FontSize >= 16,
                    $"按钮保持 34px 视觉 + ≥40px 点击热区 + ≥16px 图标 (hit={win.PlayButton.ActualWidth}x{win.PlayButton.ActualHeight}, circle={playCircle.Width}, glyph={win.PlayPauseGlyph.FontSize})");

                Check(win.MediaElapsedText.FontSize >= 11
                    && win.MediaRemainingText.FontSize >= 11
                    && win.ProgressTipText.FontSize >= 11
                    && trackBrush.Color == Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF),
                    $"时间/气泡字号 ≥11pt 且未播放轨道高对比 #4DFFFFFF (time={win.MediaElapsedText.FontSize}, tip={win.ProgressTipText.FontSize}, track={trackBrush.Color})");

                Check(trackBounds.Bottom <= timeBounds.Top + 0.1
                    && timeBounds.Bottom <= btnBounds.Top + 0.1
                    && Math.Abs((btnBounds.Left + btnBounds.Right) / 2 - (trackBounds.Left + trackBounds.Right) / 2) <= 1.0,
                    $"时间行位于进度条正下方、按钮独立成行居中 (trackB={trackBounds.Bottom:F1}, time=[{timeBounds.Top:F1}..{timeBounds.Bottom:F1}], btnT={btnBounds.Top:F1})");

                Check(win.ExpandedContent.Width is >= 420 and <= 480
                    && win.ProgressTrack.ActualWidth >= 270
                    && win.Height >= 200,
                    $"音乐卡片自适应宽且按需撑高窗口容纳 176px 卡片与过冲 (cardW={win.ExpandedContent.Width}, trackW={win.ProgressTrack.ActualWidth:F1}, winH={win.Height})");

                Check(Math.Abs((win.ProgressFill.Width / win.ProgressTrack.ActualWidth) - (84.0 / 228)) < 0.002
                    && win.MediaElapsedText.Text == "1:24"
                    && win.MediaRemainingText.Text == "-2:24",
                    $"首帧进度与真实已播/剩余时间精确 ({win.MediaElapsedText.Text} / {win.MediaRemainingText.Text})");

                Shot("media-short");

                // 2. 两行自然换行（行高 20 = 4px 网格且在 100%/125%/150%/175%/200% 全为整物理像素）与多 DPI 复验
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
                    var trkRect = Bounds(win.ProgressTrack);
                    var tmRect = Bounds(win.MediaTimeRow);
                    var ctrlRect = Bounds(win.TransportPanel);
                    var colRect = Bounds(win.ExpandedInfo);

                    Check(win.ExpandedTitle.TextWrapping == TextWrapping.Wrap
                        && win.ExpandedTitle.LineHeight is >= 20 and <= 21
                        && Equals(win.ExpandedTitle.ToolTip, title)
                        && titleRect.Height is > 21 and <= 44.5
                        && titleRect.Bottom <= subRect.Top + 0.1
                        && subRect.Bottom <= trkRect.Top - 12
                        && trkRect.Bottom <= tmRect.Top + 0.1
                        && tmRect.Bottom <= ctrlRect.Top + 0.1
                        && colRect.Top >= 10 && colRect.Bottom <= 166,
                        $"两行歌名（15/{win.ExpandedTitle.LineHeight:F0}）无重叠且留白充足 ({title[..Math.Min(12, title.Length)]}…): col=[{colRect.Top:F1}..{colRect.Bottom:F1}], titleH={titleRect.Height:F1}");

                    Shot($"media-title-{++titleIndex}");
                }

                // 2b. 全缩放档位（100%–300%，含 110%/125%/133%/150%/175%/225%/250%）独立根元素 DPI 实测：
                //     验证 UseLayoutRounding 在任意非整数缩放下均稳定折为两行（绝不掉回单行、绝不溢出第三行）
                foreach (var dpiScale in new[] { 1.0, 1.1, 1.25, 1.33, 1.5, 1.75, 2.0, 2.25, 2.5, 3.0 })
                {
                    var probeTitle = new TextBlock
                    {
                        FontFamily = win.ExpandedTitle.FontFamily,
                        FontSize = win.ExpandedTitle.FontSize,
                        FontWeight = win.ExpandedTitle.FontWeight,
                        TextWrapping = win.ExpandedTitle.TextWrapping,
                        TextTrimming = win.ExpandedTitle.TextTrimming,
                        LineHeight = win.ExpandedTitle.LineHeight,
                        LineStackingStrategy = win.ExpandedTitle.LineStackingStrategy,
                        MaxHeight = win.ExpandedTitle.MaxHeight,
                        UseLayoutRounding = true,
                        Text = "这是一首歌名很长很长的歌曲现场特别演奏版本而且需要完整的两行显示",
                    };
                    VisualTreeHelper.SetRootDpi(probeTitle, new DpiScale(dpiScale, dpiScale));
                    probeTitle.Measure(new Size(276, double.PositiveInfinity));
                    probeTitle.Arrange(new Rect(0, 0, 276, probeTitle.DesiredSize.Height));
                    Check(probeTitle.DesiredSize.Height is >= 40.0 and <= 44.0,
                        $"全缩放两行换行实测 ({dpiScale:P0}): desiredH={probeTitle.DesiredSize.Height:F2} (LineH={probeTitle.LineHeight}, MaxH={probeTitle.MaxHeight})");
                }

                // 切回短歌名用于悬停与拖拽验证
                scheduler.Pin("media", card);
                WpfTestHost.PumpUntil(() => win.ExpandedTitle.Text == card.Title, 1500);
                WpfTestHost.PumpUntil(() => !win.IsRenderHooked, 2500);
                win.IslandBody.UpdateLayout();

                // 3. 纯悬停态：精简反馈（仅加粗 4→7px + 12px 圆滑块 + 11pt 时间气泡），气泡与歌手/滑块零重叠
                win.SetProgressHoverState(true, 0.72);
                WpfTestHost.PumpUntil(() => !win.IsRenderHooked && win.IsProgressSpringsAtRest, 2000);
                win.IslandBody.UpdateLayout();

                var hoverSubBounds = Bounds(win.ExpandedSubtitle);
                var hoverTipBounds = Bounds(win.ProgressTip);
                var hoverTrackBounds = Bounds(win.ProgressTrack);
                var hoverTrackCenterY = (hoverTrackBounds.Top + hoverTrackBounds.Bottom) / 2;
                var hoverThumbHalfH = (win.ProgressThumb.Height * win.ProgressThumbScale.ScaleY) / 2;

                Check(win.ProgressTrackScale.ScaleY > 1.70
                    && win.ProgressThumbScale.ScaleX is > 0.95 and < 1.05
                    && Math.Abs(win.ProgressThumbScale.ScaleX - win.ProgressThumbScale.ScaleY) < 0.001
                    && win.ProgressTipText.Text == "2:44"
                    && win.MediaElapsedText.Text == "1:24",
                    $"纯悬停态加粗 + 等比圆滑块 + 预览气泡正常 (scaleY={win.ProgressTrackScale.ScaleY:F2}, thumb={win.ProgressThumbScale.ScaleX:F2}, tip={win.ProgressTipText.Text})");

                Check(hoverTipBounds.Top >= hoverSubBounds.Bottom - 0.1
                    && hoverTipBounds.Bottom <= (hoverTrackCenterY - hoverThumbHalfH) + 0.5
                    && hoverTipBounds.Left >= hoverTrackBounds.Left - 0.1
                    && hoverTipBounds.Right <= hoverTrackBounds.Right + 0.1,
                    $"悬停气泡与歌手行/滑块零重叠且不越界 (subB={hoverSubBounds.Bottom:F1}, tip=[{hoverTipBounds.Top:F1}..{hoverTipBounds.Bottom:F1}], thumbTop={hoverTrackCenterY - hoverThumbHalfH:F1})");

                Shot("media-hover");

                // 4. 拖拽态：等比按压放大 1.18×（无速度拉伸变形）、实时更新时间、气泡防遮挡
                Check(win.BeginSeekAt(0.20), "开始拖拽 Seek");
                win.UpdateSeekAt(0.75);
                var maxAnisotropy = 0.0;
                WpfTestHost.PumpUntil(() =>
                {
                    var diff = Math.Abs(win.ProgressThumbScale.ScaleX - win.ProgressThumbScale.ScaleY);
                    if (diff > maxAnisotropy) maxAnisotropy = diff;
                    return win.IsProgressSpringsAtRest && !win.IsRenderHooked;
                }, 2000);
                win.IslandBody.UpdateLayout();

                var dragSubBounds = Bounds(win.ExpandedSubtitle);
                var dragTipBounds = Bounds(win.ProgressTip);
                var dragTrackBounds = Bounds(win.ProgressTrack);
                var dragTimeBounds = Bounds(win.MediaTimeRow);
                var dragTrackCenterY = (dragTrackBounds.Top + dragTrackBounds.Bottom) / 2;
                var dragThumbHalfH = (win.ProgressThumb.Height * win.ProgressThumbScale.ScaleY) / 2;

                Check(maxAnisotropy < 0.001
                    && win.ProgressThumbScale.ScaleX is > 1.15 and < 1.25
                    && win.MediaElapsedText.Text == "2:51"
                    && win.MediaRemainingText.Text == "-0:57"
                    && win.ProgressTipText.Text == "2:51",
                    $"拖拽滑块保持纯圆等比放大 1.18× 且实时更新时间 (aniso={maxAnisotropy:F4}, thumb={win.ProgressThumbScale.ScaleX:F2}, {win.MediaElapsedText.Text}/{win.MediaRemainingText.Text})");

                Check(dragTipBounds.Top >= dragSubBounds.Bottom - 0.1
                    && dragTipBounds.Bottom <= (dragTrackCenterY - dragThumbHalfH) + 0.5
                    && (dragTrackCenterY + dragThumbHalfH) <= dragTimeBounds.Top + 1.5,
                    $"拖拽态气泡、滑块与歌手/时间行零重叠 (subB={dragSubBounds.Bottom:F1}, tip=[{dragTipBounds.Top:F1}..{dragTipBounds.Bottom:F1}], thumb=[{dragTrackCenterY - dragThumbHalfH:F1}..{dragTrackCenterY + dragThumbHalfH:F1}], timeT={dragTimeBounds.Top:F1})");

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
                    var trkRect = Bounds(win.ProgressTrack);
                    Check(win.ProgressFill.Width >= 0 && win.ProgressFill.Width <= win.ProgressTrack.ActualWidth
                        && tipRect.Left >= trkRect.Left - 0.1
                        && tipRect.Right <= trkRect.Right + 0.1
                        && win.MediaElapsedText.Text == expectedElapsed
                        && win.MediaRemainingText.Text == expectedRem,
                        $"端点 {fraction:P0} 填充与气泡不出界且时间精确 ({win.MediaElapsedText.Text} / {win.MediaRemainingText.Text})");
                }

                // 5. 悬停退场动画全程零布局 + 收起自动还原窗口高度至 168 且 0 CPU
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

                Check(layoutPasses == 0 && win.IsProgressSpringsAtRest && !win.IsRenderHooked,
                    $"悬停退场动画严格零布局更新且停稳摘除渲染循环 (layoutPasses={layoutPasses})");

                win.BeginSeekAt(0.8);
                win.Collapse();
                WpfTestHost.PumpUntil(() => !win.IsRenderHooked, 2500);
                Check(!win.IsSeeking && win.IsProgressSpringsAtRest && !win.IsRenderHooked
                    && win.ProgressThumbScale.ScaleX < 0.001
                    && Math.Abs(win.Height - 168) < 0.1,
                    $"收起取消拖拽、弹簧归零停渲染且窗口高度还原至 168 (winH={win.Height})");

                // 6. 超一小时、未知时长、只读媒体、无进度条降级
                scheduler.Pin("media", card with { Progress = 1.0, ProgressDuration = TimeSpan.FromSeconds(4502) });
                win.ToggleExpanded();
                WpfTestHost.PumpUntil(() => win.MediaElapsedText.Text == "1:15:02" && !win.IsRenderHooked, 2500);
                Check(win.MediaElapsedText.Text == "1:15:02" && win.MediaRemainingText.Text == "-0:00",
                    "超一小时音频自动切换 H:MM:SS 格式");

                scheduler.Pin("media", card with { ProgressDuration = null });
                WpfTestHost.PumpUntil(() => win.MediaTimeRow.Visibility == Visibility.Collapsed, 1500);
                Check(win.MediaTimeRow.Visibility == Visibility.Collapsed && win.ProgressTip.Opacity == 0,
                    "未知时长隐藏时间行与气泡，绝不编造时间");

                scheduler.Pin("media", card with { CanSeek = false });
                WpfTestHost.PumpUntil(() => !win.IsProgressSeekable, 1500);
                Check(!win.BeginSeekAt(0.5) && !win.IsSeeking, "只读媒体拒绝发起 Seek");

                scheduler.Pin("media", card with { Progress = null, ProgressDuration = null, CanSeek = false });
                WpfTestHost.PumpUntil(() => win.ProgressHitTarget.Visibility == Visibility.Collapsed, 1500);
                WpfTestHost.PumpUntil(() => !win.IsRenderHooked, 2500);
                win.IslandBody.UpdateLayout();
                Check(win.ProgressHitTarget.Visibility == Visibility.Collapsed
                    && win.ProgressFill.Width == 0
                    && win.TransportPanel.HorizontalAlignment == HorizontalAlignment.Left
                    && Math.Abs(win.Height - 168) < 0.1,
                    $"无进度条媒体隐藏轨道、按钮左对齐且恢复 140 卡高/168 窗高 (winH={win.Height})");
                Shot("media-no-progress");

                // 7. 非音乐卡零回归 + 全程零拆树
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
                    && win.MediaTimeRow.Visibility == Visibility.Collapsed
                    && win.TransportPanel.Visibility == Visibility.Collapsed
                    && Math.Abs(win.Height - 168) < 0.1
                    && ReferenceEquals(win.ExpandedInfo.Parent, initialInfoParent)
                    && ReferenceEquals(win.ProgressHitTarget.Parent, initialProgressParent),
                    "非音乐卡保持 140px 原版布局零回归且全程未拆装可视树");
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
