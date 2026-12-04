using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using IslandX.Contracts;
using IslandX.Interop;

namespace IslandX.Providers;

/// <summary>
/// 外接存储（U 盘 / 移动硬盘）插拔与安全弹出通知（纯事件驱动、零轮询）。
///
/// 与 <see cref="ClipboardProvider"/> 保持一致的解耦边界：自带一个隐藏的顶层消息窗口接收
/// <c>WM_DEVICECHANGE</c>（Windows 仅向顶层窗口广播卷插拔消息，不能用 <c>HWND_MESSAGE</c>），
/// 不依赖也不反向引用岛体窗口。消息回调只做结构体解析与去重，磁盘容量与卷标探测全部卸载到
/// 后台线程并兜底异常，避免慢速盘或 BitLocker 锁定卷卡住 UI 线程。
/// </summary>
public sealed class UsbDeviceProvider : IIslandProvider, IDisposable
{
    public const string ProviderKey = "usb";

    public const int WM_DEVICECHANGE = 0x0219;
    public const int DBT_DEVICEARRIVAL = 0x8000;
    public const int DBT_DEVICEREMOVECOMPLETE = 0x8004;
    public const uint DBT_DEVTYP_VOLUME = 0x00000002;

    internal const ushort DBTF_NET = 0x0002;
    internal const int DedupWindowMs = 1500;

    private static readonly TimeSpan Dwell = TimeSpan.FromSeconds(3.5);

    private readonly Lock _gate = new();
    private readonly Func<long> _clockMs;
    private readonly Func<IReadOnlyList<string>, string?> _driveDetailProbe;
    private readonly bool _subscribeWindowEvents;
    private readonly Dictionary<(string DrivesKey, bool IsArrival), long> _recentEvents = [];

    private HwndSource? _source;
    private volatile bool _started;
    private volatile bool _disposed;
    private long _generation;

    public string Id => ProviderKey;

    public event Action<IslandActivity?>? ActivityChanged;

    public UsbDeviceProvider()
        : this(clockMs: null, driveDetailProbe: null, subscribeWindowEvents: true)
    {
    }

    internal UsbDeviceProvider(
        Func<long>? clockMs,
        Func<IReadOnlyList<string>, string?>? driveDetailProbe,
        bool subscribeWindowEvents = false)
    {
        _clockMs = clockMs ?? (() => Environment.TickCount64);
        _driveDetailProbe = driveDetailProbe ?? ProbeDriveDetail;
        _subscribeWindowEvents = subscribeWindowEvents;
    }

    internal IntPtr SinkHandle
    {
        get
        {
            lock (_gate) return _source?.Handle ?? IntPtr.Zero;
        }
    }

    public Task StartAsync()
    {
        long generation;
        lock (_gate)
        {
            if (_disposed || _started) return Task.CompletedTask;
            _started = true;
            generation = Interlocked.Increment(ref _generation);
            _recentEvents.Clear();
        }

        if (!_subscribeWindowEvents) return Task.CompletedTask;

        var appDispatcher = Application.Current?.Dispatcher;
        if (appDispatcher is not null && !appDispatcher.CheckAccess())
        {
            if (appDispatcher.HasShutdownStarted) return Task.CompletedTask;
            return appDispatcher.InvokeAsync(() => CreateSink(generation)).Task;
        }

        CreateSink(generation);
        return Task.CompletedTask;
    }

    public void Stop()
    {
        HwndSource? sourceToDispose;
        lock (_gate)
        {
            if (!_started && _source is null) return;
            _started = false;
            Interlocked.Increment(ref _generation);
            _recentEvents.Clear();
            sourceToDispose = _source;
            _source = null;
        }

        DisposeHwndSource(sourceToDispose);
    }

    public void Dispose()
    {
        HwndSource? sourceToDispose;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _started = false;
            Interlocked.Increment(ref _generation);
            _recentEvents.Clear();
            sourceToDispose = _source;
            _source = null;
        }

        DisposeHwndSource(sourceToDispose);
    }

    private void CreateSink(long generation)
    {
        lock (_gate)
        {
            if (!_started || _disposed || Volatile.Read(ref _generation) != generation)
                return;
        }

        HwndSource? source = null;
        try
        {
            // 必须是不可见的顶层窗口（ParentWindow = 0、不含 WS_VISIBLE）：
            // Windows 不会向 HWND_MESSAGE 广播 WM_DEVICECHANGE 卷消息。
            source = new HwndSource(new HwndSourceParameters("IslandX.UsbDeviceSink")
            {
                WindowStyle = 0,
                ExtendedWindowStyle = NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE,
                ParentWindow = IntPtr.Zero,
                Width = 0,
                Height = 0,
            });
            source.AddHook(OnMessage);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[usb] 创建设备监听窗口失败: {ex.Message}");
            DisposeHwndSource(source);
            return;
        }

        bool committed;
        lock (_gate)
        {
            if (_started && !_disposed && Volatile.Read(ref _generation) == generation)
            {
                _source = source;
                committed = true;
            }
            else
            {
                committed = false;
            }
        }

        if (!committed)
        {
            DisposeHwndSource(source);
        }
    }

    private void DisposeHwndSource(HwndSource? source)
    {
        if (source is null) return;

        if (source.CheckAccess())
        {
            try
            {
                source.RemoveHook(OnMessage);
                source.Dispose();
            }
            catch
            {
                // 退出路径不抛异常
            }

            return;
        }

        var dispatcher = source.Dispatcher;
        if (dispatcher is not null && !dispatcher.HasShutdownFinished)
        {
            try
            {
                dispatcher.BeginInvoke(() =>
                {
                    try
                    {
                        source.RemoveHook(OnMessage);
                        source.Dispose();
                    }
                    catch
                    {
                        // 退出路径不抛异常
                    }
                });
            }
            catch
            {
                // 退出路径不抛异常
            }
        }
    }

    private IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_DEVICECHANGE)
            HandleDeviceChange(wParam, lParam);

        return IntPtr.Zero;
    }

    /// <summary>
    /// 处理 <c>WM_DEVICECHANGE</c> 消息。始终非阻塞：绝不在调用线程直接访问 <see cref="DriveInfo"/>。
    /// </summary>
    internal void HandleDeviceChange(IntPtr wParam, IntPtr lParam)
    {
        if (!_started || _disposed || lParam == IntPtr.Zero) return;

        var eventCode = wParam.ToInt64();
        bool isArrival;
        if (eventCode == DBT_DEVICEARRIVAL)
            isArrival = true;
        else if (eventCode == DBT_DEVICEREMOVECOMPLETE)
            isArrival = false;
        else
            return;

        DEV_BROADCAST_HDR hdr;
        try
        {
            hdr = Marshal.PtrToStructure<DEV_BROADCAST_HDR>(lParam);
        }
        catch
        {
            return;
        }

        if (hdr.dbch_devicetype != DBT_DEVTYP_VOLUME) return;
        // DEV_BROADCAST_VOLUME = 12 字节头 + 4 字节 dbcv_unitmask + 2 字节 dbcv_flags = 18 字节
        if (hdr.dbch_size < 18) return;

        uint unitMask;
        ushort flags;
        try
        {
            unitMask = unchecked((uint)Marshal.ReadInt32(lParam, 12));
            flags = unchecked((ushort)Marshal.ReadInt16(lParam, 16));
        }
        catch
        {
            return;
        }

        // 网络映射盘（SMB 等）不视为外接 USB 存储
        if ((flags & DBTF_NET) != 0) return;

        var drives = ParseDriveLetters(unitMask);
        if (drives.Count == 0) return;

        var drivesKey = FormatDriveKey(drives);
        long generation;

        lock (_gate)
        {
            if (!_started || _disposed) return;

            var nowMs = _clockMs();
            var dedupKey = (drivesKey, isArrival);
            if (_recentEvents.TryGetValue(dedupKey, out var lastMs)
                && nowMs - lastMs >= 0
                && nowMs - lastMs < DedupWindowMs)
            {
                return;
            }

            _recentEvents[dedupKey] = nowMs;
            PruneRecentLocked(nowMs);
            generation = Volatile.Read(ref _generation);
        }

        if (!isArrival)
        {
            // 弹出/拔出事件中盘符已卸载，直接构造活动，不碰磁盘 I/O
            ActivityChanged?.Invoke(BuildUsbActivity(drives, isArrival: false, detail: null));
            return;
        }

        // 接入事件的卷标与可用空间查询卸载到后台线程，避免阻塞 UI 线程消息泵
        _ = Task.Run(() =>
        {
            if (!_started || _disposed || Volatile.Read(ref _generation) != generation)
                return;

            string? detail = null;
            try
            {
                detail = _driveDetailProbe(drives);
            }
            catch
            {
                // BitLocker 锁定、未格式化或瞬间拔出的驱动器静默回落到默认文案
                detail = null;
            }

            if (!_started || _disposed || Volatile.Read(ref _generation) != generation)
                return;

            ActivityChanged?.Invoke(BuildUsbActivity(drives, isArrival: true, detail));
        });
    }

    internal static IReadOnlyList<string> ParseDriveLetters(uint unitMask)
    {
        var masked = unitMask & 0x03FF_FFFFu; // 仅保留 A(0)..Z(25)，忽略 26..31 越界高位
        if (masked == 0) return Array.Empty<string>();

        var result = new List<string>(2);
        for (var bit = 0; bit < 26; bit++)
        {
            if ((masked & (1u << bit)) != 0)
                result.Add($"{(char)('A' + bit)}:");
        }

        return result;
    }

    internal static IslandActivity BuildUsbActivity(
        IReadOnlyList<string> drives,
        bool isArrival,
        string? detail)
    {
        var drivesText = FormatDriveKey(drives);
        var cleanDetail = string.IsNullOrWhiteSpace(detail) ? null : detail.Trim();

        if (isArrival)
        {
            return new IslandActivity
            {
                Id = $"usb:in:{drivesText}",
                ProviderId = ProviderKey,
                Priority = ActivityPriority.High,
                Glyph = "\uE88E",
                Title = $"{drivesText} 已接入",
                Subtitle = cleanDetail ?? "外接存储",
                AutoDismissAfter = Dwell,
                WantsMainSlot = true,
            };
        }

        return new IslandActivity
        {
            Id = $"usb:out:{drivesText}",
            ProviderId = ProviderKey,
            Priority = ActivityPriority.High,
            Glyph = "\uE88E",
            Title = $"{drivesText} 已安全弹出",
            Subtitle = cleanDetail ?? "可放心拔出",
            AutoDismissAfter = Dwell,
            WantsMainSlot = true,
        };
    }

    internal static string FormatByteSize(long bytes)
    {
        if (bytes <= 0) return "0 B";

        const double kb = 1024.0;
        const double mb = kb * 1024.0;
        const double gb = mb * 1024.0;
        const double tb = gb * 1024.0;

        if (bytes >= tb) return string.Create(CultureInfo.InvariantCulture, $"{bytes / tb:0.#} TB");
        if (bytes >= gb) return string.Create(CultureInfo.InvariantCulture, $"{bytes / gb:0.#} GB");
        if (bytes >= mb) return string.Create(CultureInfo.InvariantCulture, $"{bytes / mb:0.#} MB");
        if (bytes >= kb) return string.Create(CultureInfo.InvariantCulture, $"{bytes / kb:0.#} KB");
        return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
    }

    internal static string? FormatDriveDetail(string? volumeLabel, long? availableFreeSpace, long? totalSize)
    {
        var label = string.IsNullOrWhiteSpace(volumeLabel) ? null : volumeLabel.Trim();
        var hasSpace = availableFreeSpace is >= 0 && totalSize is > 0;

        if (hasSpace)
        {
            var spaceText = $"可用 {FormatByteSize(availableFreeSpace!.Value)} / {FormatByteSize(totalSize!.Value)}";
            return label is null ? spaceText : $"{label} · {spaceText}";
        }

        return label;
    }

    private static string? ProbeDriveDetail(IReadOnlyList<string> drives)
    {
        if (drives.Count == 0) return null;

        if (drives.Count == 1)
        {
            try
            {
                var info = new DriveInfo(drives[0]);
                if (!info.IsReady) return null;

                string? label = null;
                try { label = info.VolumeLabel; } catch { }

                long? free = null;
                long? total = null;
                try
                {
                    free = info.AvailableFreeSpace;
                    total = info.TotalSize;
                }
                catch { }

                return FormatDriveDetail(label, free, total);
            }
            catch
            {
                return null;
            }
        }

        var readyCount = 0;
        long totalFree = 0;
        long totalSize = 0;
        string? singleLabel = null;

        foreach (var drive in drives)
        {
            try
            {
                var info = new DriveInfo(drive);
                if (!info.IsReady) continue;

                readyCount++;
                try
                {
                    totalFree += info.AvailableFreeSpace;
                    totalSize += info.TotalSize;
                }
                catch { }

                if (readyCount == 1)
                {
                    try { singleLabel = info.VolumeLabel; } catch { }
                }
            }
            catch
            {
                // 跳过未就绪或加密的分区，继续统计其余分区
            }
        }

        if (readyCount == 0) return null;
        if (readyCount == 1)
            return FormatDriveDetail(singleLabel, totalSize > 0 ? totalFree : null, totalSize > 0 ? totalSize : null);

        return FormatDriveDetail(
            $"{readyCount} 个分区",
            totalSize > 0 ? totalFree : null,
            totalSize > 0 ? totalSize : null);
    }

    private static string FormatDriveKey(IReadOnlyList<string> drives)
        => drives.Count > 0 ? string.Join(", ", drives) : "USB";

    private void PruneRecentLocked(long nowMs)
    {
        if (_recentEvents.Count <= 32) return;

        List<(string, bool)>? expired = null;
        foreach (var (key, ts) in _recentEvents)
        {
            if (nowMs - ts >= DedupWindowMs || nowMs < ts)
            {
                expired ??= [];
                expired.Add(key);
            }
        }

        if (expired is null) return;
        foreach (var key in expired) _recentEvents.Remove(key);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DEV_BROADCAST_HDR
    {
        internal uint dbch_size;
        internal uint dbch_devicetype;
        internal uint dbch_reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DEV_BROADCAST_VOLUME
    {
        internal uint dbcv_size;
        internal uint dbcv_devicetype;
        internal uint dbcv_reserved;
        internal uint dbcv_unitmask;
        internal ushort dbcv_flags;
    }
}
