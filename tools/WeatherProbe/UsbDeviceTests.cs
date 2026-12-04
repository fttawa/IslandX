using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using IslandX.Contracts;
using IslandX.Core;
using IslandX.Interop;
using IslandX.Providers;

namespace WeatherProbe;

internal static class UsbDeviceTests
{
    public static bool Run()
    {
        Console.WriteLine("=== 外接存储插拔提醒自检（UsbDeviceProvider，离线确定性 + STA 消息窗）===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        // 1. 位掩码盘符解析
        Check("ParseDriveLetters 覆盖 0 / 单盘 / 多盘 / Z: / 高位越界掩码",
            UsbDeviceProvider.ParseDriveLetters(0).Count == 0
            && UsbDeviceProvider.ParseDriveLetters(1u << 4).SequenceEqual(["E:"])
            && UsbDeviceProvider.ParseDriveLetters((1u << 4) | (1u << 6) | (1u << 12)).SequenceEqual(["E:", "G:", "M:"])
            && UsbDeviceProvider.ParseDriveLetters(1u << 25).SequenceEqual(["Z:"])
            && UsbDeviceProvider.ParseDriveLetters(0xFC00_0000u).Count == 0
            && UsbDeviceProvider.ParseDriveLetters((1u << 4) | 0xFC00_0000u).SequenceEqual(["E:"]),
            "位掩码解析异常");

        // 2. 容量格式化与卷标拼接
        Check("FormatByteSize 与 FormatDriveDetail 覆盖全量纲与缺失边界",
            UsbDeviceProvider.FormatByteSize(-1) == "0 B"
            && UsbDeviceProvider.FormatByteSize(0) == "0 B"
            && UsbDeviceProvider.FormatByteSize(512) == "512 B"
            && UsbDeviceProvider.FormatByteSize(1024) == "1 KB"
            && UsbDeviceProvider.FormatByteSize(1536L * 1024) == "1.5 MB"
            && UsbDeviceProvider.FormatByteSize(32L << 30) == "32 GB"
            && UsbDeviceProvider.FormatByteSize((long)(1.5 * (1L << 40))) == "1.5 TB"
            && UsbDeviceProvider.FormatDriveDetail("BACKUP", 32L << 30, 64L << 30) == "BACKUP · 可用 32 GB / 64 GB"
            && UsbDeviceProvider.FormatDriveDetail("  ", 16L << 30, 64L << 30) == "可用 16 GB / 64 GB"
            && UsbDeviceProvider.FormatDriveDetail("DATA", null, null) == "DATA"
            && UsbDeviceProvider.FormatDriveDetail(null, null, null) is null,
            "容量或卷标格式化异常");

        // 3. 活动模型构造
        var arrival = UsbDeviceProvider.BuildUsbActivity(["E:"], isArrival: true, detail: "BACKUP · 可用 28 GB / 64 GB");
        var arrivalFallback = UsbDeviceProvider.BuildUsbActivity(["E:", "F:"], isArrival: true, detail: null);
        var removal = UsbDeviceProvider.BuildUsbActivity(["E:"], isArrival: false, detail: null);
        Check("BuildUsbActivity 接入/弹出/回落与主位占槽语义准确",
            arrival.Id == "usb:in:E:"
            && arrival.ProviderId == UsbDeviceProvider.ProviderKey
            && arrival.Priority == ActivityPriority.High
            && arrival.Glyph == "\uE88E"
            && arrival.Title == "E: 已接入"
            && arrival.Subtitle == "BACKUP · 可用 28 GB / 64 GB"
            && arrival.AutoDismissAfter == TimeSpan.FromSeconds(3.5)
            && arrival.WantsMainSlot
            && arrivalFallback.Title == "E:, F: 已接入"
            && arrivalFallback.Subtitle == "外接存储"
            && removal.Id == "usb:out:E:"
            && removal.Title == "E: 已安全弹出"
            && removal.Subtitle == "可放心拔出"
            && removal.WantsMainSlot,
            $"in={arrival.Title}/{arrival.Subtitle}, out={removal.Title}/{removal.Subtitle}");

        // 4. 事件过滤、后台非阻塞探测、1500ms 同向去重、BitLocker 异常兜底、Stop/Restart 与代际拦截
        long fakeClockMs = 1000;
        var events = new List<IslandActivity>();
        using var arrivalGate = new ManualResetEventSlim();
        using var slowProbeEntered = new ManualResetEventSlim();
        using var slowProbeRelease = new ManualResetEventSlim(true);
        using var slowProbeExited = new ManualResetEventSlim(true);
        var probeShouldThrow = false;
        var callerThreadId = Environment.CurrentManagedThreadId;
        var probeThreadId = -1;

        using var usb = new UsbDeviceProvider(
            clockMs: () => Volatile.Read(ref fakeClockMs),
            driveDetailProbe: drives =>
            {
                try
                {
                    probeThreadId = Environment.CurrentManagedThreadId;
                    slowProbeEntered.Set();
                    slowProbeRelease.Wait(2000);
                    if (probeShouldThrow) throw new IOException("Simulated locked volume");
                    return "可用 10 GB / 32 GB";
                }
                finally
                {
                    slowProbeExited.Set();
                }
            },
            subscribeWindowEvents: false);

        usb.ActivityChanged += activity =>
        {
            if (activity is null) return;
            lock (events) events.Add(activity);
            arrivalGate.Set();
        };

        // 未启动忽略
        DispatchVolumeEvent(usb, UsbDeviceProvider.DBT_DEVICEARRIVAL, 1u << 4);
        Thread.Sleep(40);
        var ignoredBeforeStart = CountOf(events) == 0;

        usb.StartAsync().GetAwaiter().GetResult();

        // 过滤空指针 / 无关事件 / 非卷设备 / 过短结构体 / 网络映射盘
        usb.HandleDeviceChange(new IntPtr(UsbDeviceProvider.DBT_DEVICEARRIVAL), IntPtr.Zero);
        DispatchVolumeEvent(usb, 0x0007, 1u << 4);
        DispatchVolumeEvent(usb, UsbDeviceProvider.DBT_DEVICEARRIVAL, 1u << 4, deviceType: 0x00000005);
        DispatchVolumeEvent(usb, UsbDeviceProvider.DBT_DEVICEARRIVAL, 1u << 4, sizeOverride: 12);
        DispatchVolumeEvent(usb, UsbDeviceProvider.DBT_DEVICEARRIVAL, 1u << 4, flags: UsbDeviceProvider.DBTF_NET);
        Thread.Sleep(40);
        var filteredNoise = CountOf(events) == 0;

        // 首次接入 E: -> 后台线程探测并发出
        arrivalGate.Reset();
        DispatchVolumeEvent(usb, UsbDeviceProvider.DBT_DEVICEARRIVAL, 1u << 4);
        var arrivedOk = arrivalGate.Wait(2000)
            && SnapshotAt(events, 0) is { Id: "usb:in:E:", Subtitle: "可用 10 GB / 32 GB" }
            && CountOf(events) == 1
            && probeThreadId != callerThreadId;

        // 1500ms 内同盘符同向去重；反向弹出不误杀；重复弹出再去重
        Interlocked.Exchange(ref fakeClockMs, 1800);
        DispatchVolumeEvent(usb, UsbDeviceProvider.DBT_DEVICEARRIVAL, 1u << 4);
        Thread.Sleep(40);
        var arrivalDeduped = CountOf(events) == 1;

        DispatchVolumeEvent(usb, UsbDeviceProvider.DBT_DEVICEREMOVECOMPLETE, 1u << 4);
        var removalAllowed = CountOf(events) == 2 && SnapshotAt(events, 1)?.Id == "usb:out:E:";

        Interlocked.Exchange(ref fakeClockMs, 2200);
        DispatchVolumeEvent(usb, UsbDeviceProvider.DBT_DEVICEREMOVECOMPLETE, 1u << 4);
        var removalDeduped = CountOf(events) == 2;

        // 超过 1500ms 后模拟 BitLocker 异常 -> 安全回落「外接存储」
        probeShouldThrow = true;
        Interlocked.Exchange(ref fakeClockMs, 2600);
        arrivalGate.Reset();
        DispatchVolumeEvent(usb, UsbDeviceProvider.DBT_DEVICEARRIVAL, 1u << 4);
        var fallbackOk = arrivalGate.Wait(2000)
            && CountOf(events) == 3
            && SnapshotAt(events, 2)?.Subtitle == "外接存储";

        // 探测进行中：HandleDeviceChange 必须立即非阻塞返回；Stop() 后旧代际结果必须被丢弃，且支持重启再接事件
        probeShouldThrow = false;
        slowProbeEntered.Reset();
        slowProbeRelease.Reset();
        slowProbeExited.Reset();
        Interlocked.Exchange(ref fakeClockMs, 5000);
        var sw = Stopwatch.StartNew();
        DispatchVolumeEvent(usb, UsbDeviceProvider.DBT_DEVICEARRIVAL, 1u << 5);
        var dispatchMs = sw.ElapsedMilliseconds;
        var entered = slowProbeEntered.Wait(1500);
        usb.Stop();
        slowProbeRelease.Set();
        var exited = slowProbeExited.Wait(1500);
        Thread.Sleep(30);
        var nonBlocking = dispatchMs < 500;
        var staleDropped = nonBlocking && entered && exited && CountOf(events) == 3;

        usb.StartAsync().GetAwaiter().GetResult();
        Interlocked.Exchange(ref fakeClockMs, 8000);
        DispatchVolumeEvent(usb, UsbDeviceProvider.DBT_DEVICEREMOVECOMPLETE, 1u << 5);
        var restartedOk = CountOf(events) == 4 && SnapshotAt(events, 3)?.Id == "usb:out:F:";
        usb.Stop();

        Check("HandleDeviceChange 过滤/非阻塞探测/1500ms 去重/异常回落与停启代际护栏",
            ignoredBeforeStart && filteredNoise && arrivedOk && arrivalDeduped
            && removalAllowed && removalDeduped && fallbackOk && staleDropped && restartedOk,
            $"pre={ignoredBeforeStart}, flt={filteredNoise}, arr={arrivedOk}, aDedup={arrivalDeduped}, rem={removalAllowed}, rDedup={removalDeduped}, fb={fallbackOk}, nb={nonBlocking}({dispatchMs}ms), stale={staleDropped}, restart={restartedOk}");

        // 5. STA 真实顶层隐藏消息窗生命周期（独立于 IslandWindow）
        var sinkSta = WpfTestHost.Run(() =>
        {
            const int GWL_STYLE = -16;
            const long WS_VISIBLE = 0x1000_0000L;
            const long WS_CHILD = 0x4000_0000L;

            using var live = new UsbDeviceProvider();
            live.StartAsync().GetAwaiter().GetResult();
            var h1 = live.SinkHandle;
            var style1 = h1 != IntPtr.Zero ? NativeMethods.GetWindowLongPtr(h1, GWL_STYLE).ToInt64() : -1;
            var exStyle1 = h1 != IntPtr.Zero ? NativeMethods.GetWindowLongPtr(h1, NativeMethods.GWL_EXSTYLE).ToInt64() : 0;
            var hiddenTopLevel1 = h1 != IntPtr.Zero
                && (style1 & (WS_VISIBLE | WS_CHILD)) == 0
                && (exStyle1 & NativeMethods.WS_EX_TOOLWINDOW) != 0
                && (exStyle1 & NativeMethods.WS_EX_NOACTIVATE) != 0;

            live.Stop();
            var hAfterStop = live.SinkHandle;
            live.StartAsync().GetAwaiter().GetResult();
            var h2 = live.SinkHandle;
            live.Stop();
            var ok = hiddenTopLevel1 && hAfterStop == IntPtr.Zero && h2 != IntPtr.Zero && live.SinkHandle == IntPtr.Zero;
            return (ok, $"h1=0x{h1.ToInt64():X}, style=0x{style1:X}, ex=0x{exStyle1:X}, afterStop=0x{hAfterStop.ToInt64():X}, h2=0x{h2.ToInt64():X}");
        });
        Check("STA 顶层隐藏消息窗创建/销毁与可重启生命周期", sinkSta.Ok, sinkSta.Detail);

        // 6. ActivityScheduler 集成：占主位压过媒体播放且不被歌词刷掉，同时让位于 Critical 预警
        using var schedUsb = new UsbDeviceProvider(clockMs: () => 10_000, driveDetailProbe: _ => null, subscribeWindowEvents: false);
        var mediaStub = new StubProvider("media");
        var weatherStub = new StubProvider("weather");
        var scheduler = new ActivityScheduler();
        ActivitySet? latest = null;
        scheduler.WinnerChanged += s => latest = s;
        scheduler.Register(mediaStub);
        scheduler.Register(weatherStub);
        scheduler.Register(schedUsb);
        schedUsb.StartAsync().GetAwaiter().GetResult();

        mediaStub.Emit(new IslandActivity
        {
            Id = "media:current",
            ProviderId = "media",
            Priority = ActivityPriority.Normal,
            Title = "Song",
            Lyric = "Line 1",
            HasTransportControls = true,
        });
        DispatchVolumeEvent(schedUsb, UsbDeviceProvider.DBT_DEVICEREMOVECOMPLETE, 1u << 4);
        var tookMain = latest?.Main?.Id == "usb:out:E:";

        mediaStub.Emit(new IslandActivity
        {
            Id = "media:current",
            ProviderId = "media",
            Priority = ActivityPriority.Normal,
            Title = "Song",
            Lyric = "Line 2",
            HasTransportControls = true,
        });
        var keptOverMedia = latest?.Main?.Id == "usb:out:E:";

        weatherStub.Emit(new IslandActivity
        {
            Id = "weather:alert",
            ProviderId = "weather",
            Priority = ActivityPriority.Critical,
            Title = "暴雨红色预警",
            WantsMainSlot = true,
        });
        var yieldedCritical = latest?.Main?.Id == "weather:alert";
        schedUsb.Stop();

        Check("ActivityScheduler 集成：主位展示外接存储提醒、不被媒体刷掉并让位于 Critical 预警",
            tookMain && keptOverMedia && yieldedCritical,
            $"tookMain={tookMain}, keptOverMedia={keptOverMedia}, yieldedCritical={yieldedCritical}, main={latest?.Main?.Id}");

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private sealed class StubProvider(string id) : IIslandProvider
    {
        public string Id { get; } = id;
        public event Action<IslandActivity?>? ActivityChanged;
        public Task StartAsync() => Task.CompletedTask;
        public void Stop() { }
        public void Emit(IslandActivity? activity) => ActivityChanged?.Invoke(activity);
    }

    private static void DispatchVolumeEvent(
        UsbDeviceProvider provider,
        int wParamEvent,
        uint unitMask,
        uint deviceType = UsbDeviceProvider.DBT_DEVTYP_VOLUME,
        ushort flags = 0,
        uint? sizeOverride = null)
    {
        var structSize = (uint)Marshal.SizeOf<UsbDeviceProvider.DEV_BROADCAST_VOLUME>();
        var vol = new UsbDeviceProvider.DEV_BROADCAST_VOLUME
        {
            dbcv_size = sizeOverride ?? structSize,
            dbcv_devicetype = deviceType,
            dbcv_reserved = 0,
            dbcv_unitmask = unitMask,
            dbcv_flags = flags,
        };

        var ptr = Marshal.AllocHGlobal((int)structSize);
        try
        {
            Marshal.StructureToPtr(vol, ptr, false);
            provider.HandleDeviceChange(new IntPtr(wParamEvent), ptr);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static int CountOf(List<IslandActivity> list)
    {
        lock (list) return list.Count;
    }

    private static IslandActivity? SnapshotAt(List<IslandActivity> list, int index)
    {
        lock (list) return index >= 0 && index < list.Count ? list[index] : null;
    }
}
