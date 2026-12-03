using System.Net.NetworkInformation;
using IslandX.Contracts;
using Windows.Networking.Connectivity;

namespace IslandX.Providers;

internal enum NetworkConnectivityState
{
    Unknown,
    Offline,
    CaptiveOrLocal,
    Online,
}

internal readonly record struct NetworkSnapshot(
    NetworkConnectivityState State,
    string? NetworkName);

/// <summary>
/// 网络状态切换提醒：感知断网、网络受限/需认证、恢复联网，以及在线切换网络（如切换 Wi-Fi）。
///
/// 全程事件驱动、零轮询：同时监听 WinRT <see cref="NetworkInformation.NetworkStatusChanged"/> 与
/// .NET <see cref="NetworkChange.NetworkAvailabilityChanged"/>，再经 800ms 防抖合并网卡切换期间的
/// 连续抖动。启动时先在后台静默采样当前状态作为基线，不弹多余通知。
/// </summary>
public sealed class NetworkStatusProvider : IIslandProvider
{
    public const string ProviderKey = "network";

    /// <summary>合并网卡切换 / 休眠唤醒期间连发事件的静默窗口。</summary>
    internal const int DebounceMs = 800;

    private static readonly TimeSpan OfflineDwell = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan CaptiveDwell = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan OnlineDwell = TimeSpan.FromSeconds(3.5);

    // 三个码位均已对照 Segoe Fluent Icons 与 Segoe MDL2 Assets 两套字体渲染确认：
    //   F384 = NetworkOffline（地球加禁止圈），E7BA = Warning（警告三角），E701 = Wifi。
    // 一律写成 \u 转义，避免编辑器里不可见导致误改。
    private const string GlyphOffline = "\uF384";
    private const string GlyphCaptive = "\uE7BA";
    private const string GlyphOnline = "\uE701";

    private readonly Lock _gate = new();
    private readonly Func<NetworkSnapshot> _probe;
    private readonly int _debounceMs;
    private readonly bool _subscribeSystemEvents;

    private Timer? _debounceTimer;
    private NetworkSnapshot _lastSnapshot;
    private bool _started;
    private bool _winrtSubscribed;
    private bool _netChangeSubscribed;
    private long _generation;

    public string Id => ProviderKey;

    public event Action<IslandActivity?>? ActivityChanged;

    public NetworkStatusProvider()
        : this(null, DebounceMs, subscribeSystemEvents: true)
    {
    }

    internal NetworkStatusProvider(
        Func<NetworkSnapshot>? probe,
        int debounceMs = DebounceMs,
        bool subscribeSystemEvents = false)
    {
        _probe = probe ?? ProbeCurrentConnectivity;
        _debounceMs = Math.Max(0, debounceMs);
        _subscribeSystemEvents = subscribeSystemEvents;
    }

    public async Task StartAsync()
    {
        long generation;
        lock (_gate)
        {
            if (_started) return;
            _started = true;
            _lastSnapshot = default;
            generation = Interlocked.Increment(ref _generation);
        }

        // 启动静默规则：在后台先采一次基线状态，不发出任何通知。
        // 采样抛异常时保持 Unknown，等首次有效事件建立基线，避免编造虚假断网后再误报"已恢复"。
        NetworkSnapshot initial;
        try
        {
            initial = await Task.Run(_probe).ConfigureAwait(false);
        }
        catch
        {
            initial = default;
        }

        var normalizedInitial = NormalizeSnapshot(initial);
        bool shouldSubscribe;
        lock (_gate)
        {
            if (!_started || Volatile.Read(ref _generation) != generation) return;

            _lastSnapshot = normalizedInitial;
            shouldSubscribe = _subscribeSystemEvents;
        }

        if (!shouldSubscribe) return;

        // 外部静态事件的订阅放在锁外执行，避免与系统回调线程争用 _gate 形成锁序反转。
        var (winrtOk, netChangeOk) = SubscribeSystemEvents();

        bool committed;
        lock (_gate)
        {
            if (_started && Volatile.Read(ref _generation) == generation)
            {
                _winrtSubscribed = winrtOk;
                _netChangeSubscribed = netChangeOk;
                committed = true;
            }
            else
            {
                committed = false;
            }
        }

        if (!committed)
        {
            UnsubscribeSystemEvents(winrtOk, netChangeOk);
        }
    }

    public void Stop()
    {
        Timer? timerToDispose;
        bool unsubWinRt;
        bool unsubNetChange;

        lock (_gate)
        {
            if (!_started && !_winrtSubscribed && !_netChangeSubscribed && _debounceTimer is null)
                return;

            _started = false;
            Interlocked.Increment(ref _generation);
            _lastSnapshot = default;

            timerToDispose = _debounceTimer;
            _debounceTimer = null;

            unsubWinRt = _winrtSubscribed;
            _winrtSubscribed = false;

            unsubNetChange = _netChangeSubscribed;
            _netChangeSubscribed = false;
        }

        if (timerToDispose is not null)
        {
            try { timerToDispose.Dispose(); } catch { /* 退出路径不抛异常 */ }
        }

        UnsubscribeSystemEvents(unsubWinRt, unsubNetChange);
    }

    internal void NotifyNetworkChangeForTest() => ScheduleDebouncedProbe();

    internal static NetworkSnapshot ProbeCurrentConnectivity()
    {
        try
        {
            var profile = NetworkInformation.GetInternetConnectionProfile();
            if (profile is null)
            {
                return new NetworkSnapshot(NetworkConnectivityState.Offline, null);
            }

            var state = MapConnectivityLevel(profile.GetNetworkConnectivityLevel());
            var networkName = state == NetworkConnectivityState.Offline
                ? null
                : TryGetNetworkName(profile);

            return new NetworkSnapshot(state, networkName);
        }
        catch
        {
            // 仅在 WinRT 接口不可用或抛异常时回落到 .NET NetworkInterface 探测
            try
            {
                var available = NetworkInterface.GetIsNetworkAvailable();
                return new NetworkSnapshot(
                    available ? NetworkConnectivityState.Online : NetworkConnectivityState.Offline,
                    null);
            }
            catch
            {
                return new NetworkSnapshot(NetworkConnectivityState.Offline, null);
            }
        }
    }

    internal static NetworkConnectivityState MapConnectivityLevel(NetworkConnectivityLevel level) => level switch
    {
        NetworkConnectivityLevel.InternetAccess => NetworkConnectivityState.Online,
        NetworkConnectivityLevel.LocalAccess => NetworkConnectivityState.CaptiveOrLocal,
        NetworkConnectivityLevel.ConstrainedInternetAccess => NetworkConnectivityState.CaptiveOrLocal,
        _ => NetworkConnectivityState.Offline,
    };

    internal static string? NormalizeNetworkName(string? networkName)
        => string.IsNullOrWhiteSpace(networkName) ? null : networkName.Trim();

    internal static IslandActivity? BuildTransitionActivity(
        NetworkSnapshot previous,
        NetworkSnapshot current)
    {
        if (previous.State == NetworkConnectivityState.Unknown
            || current.State == NetworkConnectivityState.Unknown)
        {
            return null;
        }

        var prevName = NormalizeNetworkName(previous.NetworkName);
        var currName = NormalizeNetworkName(current.NetworkName);

        if (previous.State == current.State)
        {
            // 在线状态下网络名发生变化（如切换 Wi-Fi 或有线/无线互切）：
            // 忽略大小写与首尾空白差异；任一侧缺少名称时不报，防止偶发读不到 SSID 时误弹。
            if (current.State == NetworkConnectivityState.Online
                && prevName is not null
                && currName is not null
                && !string.Equals(prevName, currName, StringComparison.OrdinalIgnoreCase))
            {
                return new IslandActivity
                {
                    Id = "network:switched",
                    ProviderId = ProviderKey,
                    Priority = ActivityPriority.High,
                    Glyph = GlyphOnline,
                    Title = "已切换网络",
                    Subtitle = currName,
                    AutoDismissAfter = OnlineDwell,
                    // 切网提醒的核心信息是目标网络名，塞进 32px Split 小圆看不出切到了哪一个；
                    // 临时占主位几秒后自动让回，Priority 用 High 避免被媒体歌词 110ms 刷新挤掉。
                    WantsMainSlot = true,
                };
            }

            return null;
        }

        return current.State switch
        {
            NetworkConnectivityState.Offline => new IslandActivity
            {
                Id = "network:offline",
                ProviderId = ProviderKey,
                Priority = ActivityPriority.High,
                Glyph = GlyphOffline,
                Title = "网络已断开",
                Subtitle = "请检查网络连接",
                AutoDismissAfter = OfflineDwell,
                WantsMainSlot = true,
            },
            NetworkConnectivityState.CaptiveOrLocal => new IslandActivity
            {
                Id = "network:captive",
                ProviderId = ProviderKey,
                Priority = ActivityPriority.High,
                Glyph = GlyphCaptive,
                Title = "网络受限",
                Subtitle = currName is null ? "可能需要网页认证" : $"{currName} · 可能需要认证",
                AutoDismissAfter = CaptiveDwell,
                WantsMainSlot = true,
            },
            NetworkConnectivityState.Online => new IslandActivity
            {
                Id = "network:online",
                ProviderId = ProviderKey,
                Priority = ActivityPriority.High,
                Glyph = GlyphOnline,
                Title = "网络已恢复",
                Subtitle = currName,
                AutoDismissAfter = OnlineDwell,
                WantsMainSlot = true,
            },
            _ => null,
        };
    }

    private static NetworkSnapshot NormalizeSnapshot(NetworkSnapshot snapshot)
    {
        var cleanName = snapshot.State == NetworkConnectivityState.Offline
            ? null
            : NormalizeNetworkName(snapshot.NetworkName);
        return new NetworkSnapshot(snapshot.State, cleanName);
    }

    private static string? TryGetNetworkName(ConnectionProfile profile)
    {
        try
        {
            var ssid = profile.WlanConnectionProfileDetails?.GetConnectedSsid();
            if (!string.IsNullOrWhiteSpace(ssid)) return ssid.Trim();
        }
        catch
        {
            // 非 WLAN 连接或受限场景下静默回落到 ProfileName
        }

        try
        {
            var profileName = profile.ProfileName;
            if (!string.IsNullOrWhiteSpace(profileName)) return profileName.Trim();
        }
        catch
        {
            // 忽略读取失败
        }

        return null;
    }

    private (bool WinRt, bool NetChange) SubscribeSystemEvents()
    {
        var winrtOk = false;
        var netChangeOk = false;

        try
        {
            NetworkInformation.NetworkStatusChanged += OnWinRtNetworkStatusChanged;
            winrtOk = true;
        }
        catch
        {
            // WinRT 订阅失败时仍保留 .NET NetworkChange 回落
        }

        try
        {
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            netChangeOk = true;
        }
        catch
        {
            // 忽略不可用的事件源
        }

        return (winrtOk, netChangeOk);
    }

    private void UnsubscribeSystemEvents(bool unsubWinRt, bool unsubNetChange)
    {
        if (unsubWinRt)
        {
            try { NetworkInformation.NetworkStatusChanged -= OnWinRtNetworkStatusChanged; } catch { }
        }

        if (unsubNetChange)
        {
            try { NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged; } catch { }
        }
    }

    private void OnWinRtNetworkStatusChanged(object sender) => ScheduleDebouncedProbe();

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
        => ScheduleDebouncedProbe();

    private void ScheduleDebouncedProbe()
    {
        lock (_gate)
        {
            if (!_started) return;

            var generation = Volatile.Read(ref _generation);
            if (_debounceTimer is null)
            {
                _debounceTimer = new Timer(
                    static state =>
                    {
                        var (self, gen) = ((NetworkStatusProvider, long))state!;
                        self.EvaluateConnectivity(gen);
                    },
                    (this, generation),
                    _debounceMs,
                    Timeout.Infinite);
            }
            else
            {
                try
                {
                    _debounceTimer.Change(_debounceMs, Timeout.Infinite);
                }
                catch (ObjectDisposedException)
                {
                    _debounceTimer = null;
                }
            }
        }
    }

    private void EvaluateConnectivity(long expectedGeneration)
    {
        if (Volatile.Read(ref _generation) != expectedGeneration) return;

        NetworkSnapshot snapshot;
        try
        {
            snapshot = NormalizeSnapshot(_probe());
        }
        catch
        {
            return;
        }

        IslandActivity? activity;
        lock (_gate)
        {
            if (!_started || Volatile.Read(ref _generation) != expectedGeneration) return;

            var previous = _lastSnapshot;
            // 同态下偶发读不到网络名时保留旧名，避免下一次恢复读到原名时被误判成切网
            var nextName = snapshot.State == NetworkConnectivityState.Offline
                ? null
                : snapshot.State == previous.State
                    ? snapshot.NetworkName ?? previous.NetworkName
                    : snapshot.NetworkName;

            _lastSnapshot = new NetworkSnapshot(snapshot.State, nextName);
            activity = BuildTransitionActivity(previous, snapshot);
        }

        if (activity is not null && Volatile.Read(ref _generation) == expectedGeneration)
        {
            ActivityChanged?.Invoke(activity);
        }
    }
}
