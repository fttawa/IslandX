using System.Threading;

namespace IslandX.Core;

/// <summary>
/// 单实例互斥锁与跨进程唤醒信号。
///
/// 解决"已有实例在后台运行或刚退出收尾时，用户再次启动应用毫无反应"的问题：
/// 1. 采用每用户会话隔离的 Local\ 命名空间，并兼容旧实例异常崩溃留下的 AbandonedMutexException。
/// 2. 启动时探测旧版 0.1.1 的 Global\ 锁，避免升级过渡期间新旧两个版本同时出现两个岛。
/// 3. 已有实例正常运行时，二次启动经命名事件唤醒已有实例显形并置顶；旧实例正在退出收尾时短暂等待接管。
/// </summary>
internal sealed class SingleInstanceGuard : IDisposable
{
    public const string DefaultMutexName = @"Local\IslandX.SingleInstance.v1";
    public const string LegacyGlobalMutexName = @"Global\IslandX.SingleInstance.v1";
    public const string DefaultWakeEventName = @"Local\IslandX.Wakeup.v1";

    private readonly string _wakeEventName;
    private readonly Lock _gate = new();
    private Mutex? _mutex;
    private bool _ownsMutex;
    private EventWaitHandle? _wakeEvent;
    private RegisteredWaitHandle? _waitRegistration;
    private bool _disposed;

    public bool IsPrimaryInstance => _ownsMutex;

    private SingleInstanceGuard(string wakeEventName, Mutex? mutex, bool ownsMutex)
    {
        _wakeEventName = wakeEventName;
        _mutex = mutex;
        _ownsMutex = ownsMutex;
    }

    public static SingleInstanceGuard AcquireOrSignal(
        string mutexName = DefaultMutexName,
        string wakeEventName = DefaultWakeEventName,
        int shutdownTakeoverMs = 1500,
        string? legacyMutexName = LegacyGlobalMutexName)
    {
        // 0. 兼容从 0.1.1（Global\ 锁）直接升级：若旧版仍在运行，静默退出避免同时出现两个岛
        if (IsLegacyInstanceRunning(legacyMutexName))
        {
            return new SingleInstanceGuard(wakeEventName, mutex: null, ownsMutex: false);
        }

        Mutex? mutex = null;

        try
        {
            mutex = new Mutex(initiallyOwned: false, name: mutexName);

            // 1. 快速路径：无其它实例时 0ms 拿到锁
            if (TryWaitMutex(mutex, 0))
            {
                return new SingleInstanceGuard(wakeEventName, mutex, ownsMutex: true);
            }

            // 2. 已有实例正在运行：发唤醒信号，让已有岛体显形并置顶
            if (TrySignalWakeup(wakeEventName))
            {
                mutex.Dispose();
                return new SingleInstanceGuard(wakeEventName, mutex: null, ownsMutex: false);
            }

            // 3. 唤醒句柄不存在：旧实例可能正在退出收尾或处于极早期启动，短暂等待接管
            if (shutdownTakeoverMs > 0 && TryWaitMutex(mutex, shutdownTakeoverMs))
            {
                return new SingleInstanceGuard(wakeEventName, mutex, ownsMutex: true);
            }

            // 等待期间若旧实例刚注册好唤醒句柄，再补发一次唤醒
            TrySignalWakeup(wakeEventName);
            mutex.Dispose();
            return new SingleInstanceGuard(wakeEventName, mutex: null, ownsMutex: false);
        }
        catch (UnauthorizedAccessException)
        {
            // 同会话中已有更高权限实例持有同名互斥锁：尝试唤醒后优雅退出
            mutex?.Dispose();
            TrySignalWakeup(wakeEventName);
            return new SingleInstanceGuard(wakeEventName, mutex: null, ownsMutex: false);
        }
        catch
        {
            mutex?.Dispose();
            throw;
        }
    }

    /// <summary>主实例注册跨进程唤醒监听（事件驱动，等待期间 0 CPU）。</summary>
    public void StartListening(Action onWakeRequested)
    {
        ArgumentNullException.ThrowIfNull(onWakeRequested);

        lock (_gate)
        {
            if (_disposed || !_ownsMutex || _wakeEvent is not null) return;

            _wakeEvent = new EventWaitHandle(
                initialState: false,
                mode: EventResetMode.AutoReset,
                name: _wakeEventName);

            _waitRegistration = ThreadPool.RegisterWaitForSingleObject(
                _wakeEvent,
                (state, timedOut) =>
                {
                    if (timedOut || _disposed) return;
                    try
                    {
                        ((Action)state!).Invoke();
                    }
                    catch (Exception ex)
                    {
                        Diag.Log($"[single-instance] 唤醒回调异常: {ex.Message}");
                    }
                },
                onWakeRequested,
                Timeout.Infinite,
                executeOnlyOnce: false);
        }
    }

    private static bool IsLegacyInstanceRunning(string? legacyMutexName)
    {
        if (string.IsNullOrWhiteSpace(legacyMutexName)) return false;

        try
        {
            if (!Mutex.TryOpenExisting(legacyMutexName, out var legacy))
                return false;

            using (legacy)
            {
                if (TryWaitMutex(legacy, 0))
                {
                    try { legacy.ReleaseMutex(); } catch { }
                    return false;
                }
                return true;
            }
        }
        catch (UnauthorizedAccessException)
        {
            // 同会话存在更高权限的旧版实例持有该全局锁
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TrySignalWakeup(string wakeEventName)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(wakeEventName, out var existing))
                return false;

            using (existing)
            {
                return existing.Set();
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool TryWaitMutex(Mutex mutex, int timeoutMs)
    {
        try
        {
            return mutex.WaitOne(timeoutMs);
        }
        catch (AbandonedMutexException)
        {
            // 前一个实例异常崩溃未释放互斥锁；捕获该异常时当前线程已合法获得锁所有权
            return true;
        }
    }

    public void Dispose()
    {
        Mutex? mutexToRelease;
        bool owns;
        RegisteredWaitHandle? reg;
        EventWaitHandle? wake;

        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;

            reg = _waitRegistration;
            _waitRegistration = null;
            wake = _wakeEvent;
            _wakeEvent = null;

            mutexToRelease = _mutex;
            _mutex = null;
            owns = _ownsMutex;
            _ownsMutex = false;
        }

        if (reg is not null)
        {
            try { reg.Unregister(waitObject: null); } catch { }
        }

        if (wake is not null)
        {
            try { wake.Dispose(); } catch { }
        }

        if (mutexToRelease is not null)
        {
            if (owns)
            {
                try { mutexToRelease.ReleaseMutex(); } catch { }
            }
            try { mutexToRelease.Dispose(); } catch { }
        }
    }
}
