using System.Collections.Concurrent;

namespace Jellyfin.Plugin.MaftySubtitleTitles;

/// <summary>
/// 协调全库计划任务、单影片手动操作与入库自动增量扫描之间的并发互斥，避免同一片源被同时读写。
/// </summary>
internal static class ScanCoordinator
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> SubtitleLocks = new();
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> DiscLocks = new();
    private static int _activeFullSubtitleRuns;
    private static int _activeFullDiscRuns;

    internal static bool IsFullSubtitleScanRunning => Volatile.Read(ref _activeFullSubtitleRuns) > 0;
    internal static bool IsFullDiscScanRunning => Volatile.Read(ref _activeFullDiscRuns) > 0;

    internal static IDisposable EnterFullSubtitleScan() => new RunScope(isSubtitle: true);
    internal static IDisposable EnterFullDiscScan() => new RunScope(isSubtitle: false);

    internal static async Task<T> WithSubtitleLockAsync<T>(Guid sourceId, Func<Task<T>> action, CancellationToken ct)
    {
        var gate = SubtitleLocks.GetOrAdd(sourceId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await action().ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    internal static async Task WithSubtitleLockAsync(Guid sourceId, Func<Task> action, CancellationToken ct)
    {
        var gate = SubtitleLocks.GetOrAdd(sourceId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { await action().ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    internal static async Task<T> WithDiscLockAsync<T>(Guid sourceId, Func<Task<T>> action, CancellationToken ct)
    {
        var gate = DiscLocks.GetOrAdd(sourceId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await action().ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    internal static async Task WithDiscLockAsync(Guid sourceId, Func<Task> action, CancellationToken ct)
    {
        var gate = DiscLocks.GetOrAdd(sourceId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { await action().ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    private sealed class RunScope : IDisposable
    {
        private readonly bool _isSubtitle;
        private int _disposed;

        internal RunScope(bool isSubtitle)
        {
            _isSubtitle = isSubtitle;
            if (isSubtitle) Interlocked.Increment(ref _activeFullSubtitleRuns);
            else Interlocked.Increment(ref _activeFullDiscRuns);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (_isSubtitle) Interlocked.Decrement(ref _activeFullSubtitleRuns);
            else Interlocked.Decrement(ref _activeFullDiscRuns);
        }
    }
}
