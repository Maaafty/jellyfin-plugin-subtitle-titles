using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Jellyfin.Plugin.MaftySubtitleTitles;

/// <summary>
/// 扫描实时事件中心：以进程内发布/订阅方式将字幕扫描与蓝光探测的当前影片、当前轨道及每一步结果
/// 零轮询推送给管理后台（SSE），慢客户端自动丢弃旧事件，绝不阻塞扫描线程。
/// </summary>
public static class ScanProgressHub
{
    private const int MaxRecentEvents = 36;
    private static readonly Lock Gate = new();
    private static readonly ConcurrentDictionary<Guid, Channel<ScanEvent>> Subscribers = new();
    private static readonly LinkedList<ScanEvent> Recent = new();
    private static readonly List<FullRunState> ActiveFullRuns = [];
    private static readonly AsyncLocal<long> CurrentRunId = new();
    private static long _sequence;
    private static long _nextRunId;
    private static long _activeRunId;
    private static bool _active;
    private static string? _taskKind;
    private static int _doneItems;
    private static int _totalItems;
    private static ScanEvent? _currentItem;
    private static ScanEvent? _currentTrack;
    private static long _lastSkipTick;

    /// 标识一次扫描进度作用域；全库扫描运行时，并发单源/自动增量扫描进入静默作用域不覆盖全局看板。
    internal readonly record struct RunScope(long RunId, long PreviousRunId, bool OwnsProgress);

    private sealed class FullRunState(long runId, string taskKind, int totalItems)
    {
        public long RunId { get; } = runId;
        public string TaskKind { get; } = taskKind;
        public int DoneItems;
        public int TotalItems = Math.Max(0, totalItems);
        public ScanEvent? CurrentItem;
        public ScanEvent? CurrentTrack;
        public LinkedList<ScanEvent> Recent { get; } = new();
    }

    public sealed record ScanEvent(
        long Seq,
        string Timestamp,
        string Type,
        string TaskKind,
        Guid? PosterId = null,
        Guid? SourceId = null,
        Guid? ImageId = null,
        string? Title = null,
        string? File = null,
        int DoneItems = 0,
        int TotalItems = 0,
        int? TrackIndex = null,
        int TrackDone = 0,
        int TrackTotal = 0,
        string? Codec = null,
        string? Phase = null,
        string? DetectedTitle = null,
        string? Effects = null,
        string? Status = null,
        bool Reused = false,
        string? Detail = null,
        int? DetectedCount = null,
        int? EffectsCount = null,
        int? IssueCount = null,
        string? SubtitleState = null,
        string? DiscState = null,
        string? DolbyVisionLabel = null);

    public sealed record Snapshot(
        bool Active,
        string? TaskKind,
        int DoneItems,
        int TotalItems,
        ScanEvent? CurrentItem,
        ScanEvent? CurrentTrack,
        ScanEvent[] RecentEvents);

    internal static (Guid Id, ChannelReader<ScanEvent> Reader, Snapshot Initial) Subscribe()
    {
        var channel = Channel.CreateBounded<ScanEvent>(new BoundedChannelOptions(128)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        var id = Guid.NewGuid();
        Snapshot snapshot;
        lock (Gate)
        {
            Subscribers[id] = channel;
            snapshot = CaptureSnapshotLocked();
        }
        return (id, channel.Reader, snapshot);
    }

    internal static void Unsubscribe(Guid id)
    {
        if (Subscribers.TryRemove(id, out var channel))
            channel.Writer.TryComplete();
    }

    internal static bool IsActive
    {
        get { lock (Gate) return _active; }
    }

    internal static Snapshot GetSnapshot()
    {
        lock (Gate) return CaptureSnapshotLocked();
    }

    internal static void ResetForTests()
    {
        CurrentRunId.Value = 0;
        lock (Gate)
        {
            ActiveFullRuns.Clear();
            Recent.Clear();
            _activeRunId = 0;
            _active = false;
            _taskKind = null;
            _doneItems = 0;
            _totalItems = 0;
            _currentItem = null;
            _currentTrack = null;
            _lastSkipTick = 0;
        }
    }

    internal static RunScope BeginFullRun(string taskKind, int totalItems)
    {
        long previous = CurrentRunId.Value;
        long runId;
        ScanEvent? ev = null;
        lock (Gate)
        {
            runId = ++_nextRunId;
            var state = new FullRunState(runId, taskKind, totalItems);
            ActiveFullRuns.Add(state);
            var started = NextLocked("scan_started", taskKind, doneItems: 0, totalItems: state.TotalItems);
            AddRecentToLocked(state.Recent, started);

            // 仅当当前没有其他活跃全库扫描时接管单任务面板；已有全库任务在跑时静默排队并独立记录进度。
            if (ActiveFullRuns.Count == 1)
            {
                ActivateFullRunLocked(state);
                ev = started;
            }
        }
        CurrentRunId.Value = runId;
        if (ev is not null) Broadcast(ev);
        return new(runId, previous, OwnsProgress: true);
    }

    internal static RunScope BeginStandaloneRun(string taskKind, int totalItems)
    {
        long previous = CurrentRunId.Value;
        long runId;
        ScanEvent? ev = null;
        bool owns = false;
        lock (Gate)
        {
            if (!_active && ActiveFullRuns.Count == 0)
            {
                runId = ++_nextRunId;
                _activeRunId = runId;
                _active = true;
                _taskKind = taskKind;
                _doneItems = 0;
                _totalItems = Math.Max(0, totalItems);
                _currentItem = null;
                _currentTrack = null;
                Recent.Clear();
                ev = NextLocked("scan_started", taskKind, doneItems: 0, totalItems: _totalItems);
                AddRecentLocked(ev);
                owns = true;
            }
            else
            {
                runId = -1;
            }
        }
        CurrentRunId.Value = runId;
        if (ev is not null) Broadcast(ev);
        return new(runId, previous, owns);
    }

    internal static void EndRun(RunScope scope, string taskKind, string status, int doneItems, int totalItems, string? detail = null)
    {
        CurrentRunId.Value = scope.PreviousRunId;
        if (!scope.OwnsProgress) return;
        List<ScanEvent>? toBroadcast = null;
        lock (Gate)
        {
            RemoveFullRunLocked(scope.RunId);
            if (_activeRunId != scope.RunId) return;

            if (ActiveFullRuns.Count > 0)
            {
                // 仍有另一项全库扫描在运行：切回仍在运行的任务并推送接管快照，绝不置空闲。
                var next = ActiveFullRuns[0];
                ActivateFullRunLocked(next);
                toBroadcast =
                [
                    NextLocked("scan_started", next.TaskKind, doneItems: next.DoneItems, totalItems: next.TotalItems),
                ];
                if (next.CurrentItem is { } itemEv)
                    toBroadcast.Add(itemEv with { Seq = ++_sequence });
                if (next.CurrentTrack is { } trackEv)
                    toBroadcast.Add(trackEv with { Seq = ++_sequence });
            }
            else
            {
                _active = false;
                _activeRunId = 0;
                _doneItems = doneItems;
                _totalItems = Math.Max(_totalItems, totalItems);
                _currentItem = null;
                _currentTrack = null;
                var finished = NextLocked("scan_finished", taskKind, doneItems: _doneItems, totalItems: _totalItems,
                    status: status, detail: detail);
                AddRecentLocked(finished);
                toBroadcast = [finished];
            }
        }
        if (toBroadcast is not null)
        {
            foreach (var ev in toBroadcast) Broadcast(ev);
        }
    }

    private static bool CanEmitLocked()
    {
        long runId = CurrentRunId.Value;
        return runId == 0 || (runId > 0 && runId == _activeRunId);
    }

    private static FullRunState? FindFullRunLocked(long runId)
    {
        if (runId <= 0) return null;
        for (int i = 0; i < ActiveFullRuns.Count; i++)
        {
            if (ActiveFullRuns[i].RunId == runId) return ActiveFullRuns[i];
        }
        return null;
    }

    private static void RemoveFullRunLocked(long runId)
    {
        for (int i = 0; i < ActiveFullRuns.Count; i++)
        {
            if (ActiveFullRuns[i].RunId == runId)
            {
                ActiveFullRuns.RemoveAt(i);
                return;
            }
        }
    }

    private static void ActivateFullRunLocked(FullRunState state)
    {
        _activeRunId = state.RunId;
        _active = true;
        _taskKind = state.TaskKind;
        _doneItems = state.DoneItems;
        _totalItems = state.TotalItems;
        _currentItem = state.CurrentItem;
        _currentTrack = state.CurrentTrack;
        Recent.Clear();
        foreach (var item in state.Recent) Recent.AddLast(item);
    }

    internal static void ItemStarted(string taskKind, Guid posterId, Guid sourceId, Guid? imageId,
        string title, string? file, int trackTotal, int doneItems, int totalItems, string? phase = null)
    {
        ScanEvent? ev = null;
        lock (Gate)
        {
            long runId = CurrentRunId.Value;
            var full = FindFullRunLocked(runId);
            if (!CanEmitLocked())
            {
                if (full is not null)
                {
                    if (full.TaskKind == taskKind)
                    {
                        full.DoneItems = doneItems;
                        full.TotalItems = Math.Max(full.TotalItems, totalItems);
                    }
                    full.CurrentItem = NextLocked("item_started", taskKind, posterId: posterId, sourceId: sourceId, imageId: imageId,
                        title: title, file: file, doneItems: doneItems, totalItems: Math.Max(full.TotalItems, totalItems),
                        trackDone: 0, trackTotal: trackTotal, phase: phase);
                    full.CurrentTrack = null;
                }
                return;
            }
            if (_active && _taskKind == taskKind)
            {
                _doneItems = doneItems;
                _totalItems = Math.Max(_totalItems, totalItems);
            }
            ev = NextLocked("item_started", taskKind, posterId: posterId, sourceId: sourceId, imageId: imageId,
                title: title, file: file, doneItems: doneItems, totalItems: Math.Max(_totalItems, totalItems),
                trackDone: 0, trackTotal: trackTotal, phase: phase);
            _currentItem = ev;
            _currentTrack = null;
            if (full is not null)
            {
                if (full.TaskKind == taskKind)
                {
                    full.DoneItems = _doneItems;
                    full.TotalItems = _totalItems;
                }
                full.CurrentItem = ev;
                full.CurrentTrack = null;
            }
        }
        if (ev is not null) Broadcast(ev);
    }

    internal static void TrackStarted(string taskKind, Guid posterId, Guid sourceId, string title, string? file,
        int? trackIndex, int trackDone, int trackTotal, string? codec, string phase, string? detail = null)
    {
        ScanEvent? ev = null;
        lock (Gate)
        {
            long runId = CurrentRunId.Value;
            var full = FindFullRunLocked(runId);
            if (!CanEmitLocked())
            {
                if (full is not null)
                {
                    full.CurrentTrack = NextLocked("track_started", taskKind, posterId: posterId, sourceId: sourceId,
                        imageId: full.CurrentItem?.ImageId, title: title, file: file,
                        doneItems: full.DoneItems, totalItems: full.TotalItems,
                        trackIndex: trackIndex, trackDone: trackDone, trackTotal: trackTotal,
                        codec: codec, phase: phase, detail: detail);
                }
                return;
            }
            ev = NextLocked("track_started", taskKind, posterId: posterId, sourceId: sourceId,
                imageId: _currentItem?.ImageId, title: title, file: file,
                doneItems: _doneItems, totalItems: _totalItems,
                trackIndex: trackIndex, trackDone: trackDone, trackTotal: trackTotal,
                codec: codec, phase: phase, detail: detail);
            _currentTrack = ev;
            if (full is not null) full.CurrentTrack = ev;
        }
        if (ev is not null) Broadcast(ev);
    }

    internal static void TrackDone(string taskKind, Guid posterId, Guid sourceId, string title, string? file,
        int? trackIndex, int trackDone, int trackTotal, string? codec, string? detectedTitle,
        string? effects, string status, bool reused = false, string? detail = null)
    {
        ScanEvent? ev = null;
        lock (Gate)
        {
            long runId = CurrentRunId.Value;
            var full = FindFullRunLocked(runId);
            if (!CanEmitLocked())
            {
                if (full is not null)
                {
                    var bgEv = NextLocked("track_done", taskKind, posterId: posterId, sourceId: sourceId,
                        imageId: full.CurrentItem?.ImageId, title: title, file: file,
                        doneItems: full.DoneItems, totalItems: full.TotalItems,
                        trackIndex: trackIndex, trackDone: trackDone, trackTotal: trackTotal,
                        codec: codec, detectedTitle: detectedTitle, effects: effects, status: status,
                        reused: reused, detail: detail);
                    full.CurrentTrack = bgEv;
                    AddRecentToLocked(full.Recent, bgEv);
                }
                return;
            }
            ev = NextLocked("track_done", taskKind, posterId: posterId, sourceId: sourceId,
                imageId: _currentItem?.ImageId, title: title, file: file,
                doneItems: _doneItems, totalItems: _totalItems,
                trackIndex: trackIndex, trackDone: trackDone, trackTotal: trackTotal,
                codec: codec, detectedTitle: detectedTitle, effects: effects, status: status,
                reused: reused, detail: detail);
            _currentTrack = ev;
            AddRecentLocked(ev);
            if (full is not null)
            {
                full.CurrentTrack = ev;
                AddRecentToLocked(full.Recent, ev);
            }
        }
        if (ev is not null) Broadcast(ev);
    }

    internal static void ItemDone(string taskKind, Guid posterId, Guid sourceId, Guid? imageId,
        string title, string? file, int doneItems, int totalItems,
        int? detectedCount = null, int? effectsCount = null, int? issueCount = null,
        string? subtitleState = null, string? discState = null, string? dolbyVisionLabel = null,
        string? detail = null, bool recordInFeed = true)
    {
        ScanEvent? ev = null;
        lock (Gate)
        {
            long runId = CurrentRunId.Value;
            var full = FindFullRunLocked(runId);
            if (!CanEmitLocked())
            {
                if (full is not null)
                {
                    if (full.TaskKind == taskKind)
                    {
                        full.DoneItems = doneItems;
                        full.TotalItems = Math.Max(full.TotalItems, totalItems);
                    }
                    var bgEv = NextLocked("item_done", taskKind, posterId: posterId, sourceId: sourceId, imageId: imageId,
                        title: title, file: file, doneItems: doneItems, totalItems: Math.Max(full.TotalItems, totalItems),
                        detectedCount: detectedCount, effectsCount: effectsCount, issueCount: issueCount,
                        subtitleState: subtitleState, discState: discState, dolbyVisionLabel: dolbyVisionLabel,
                        detail: detail);
                    if (full.CurrentItem?.SourceId == sourceId)
                    {
                        full.CurrentItem = bgEv;
                        full.CurrentTrack = null;
                    }
                    if (recordInFeed) AddRecentToLocked(full.Recent, bgEv);
                }
                return;
            }
            if (_active && _taskKind == taskKind)
            {
                _doneItems = doneItems;
                _totalItems = Math.Max(_totalItems, totalItems);
            }
            ev = NextLocked("item_done", taskKind, posterId: posterId, sourceId: sourceId, imageId: imageId,
                title: title, file: file, doneItems: doneItems, totalItems: Math.Max(_totalItems, totalItems),
                detectedCount: detectedCount, effectsCount: effectsCount, issueCount: issueCount,
                subtitleState: subtitleState, discState: discState, dolbyVisionLabel: dolbyVisionLabel,
                detail: detail);
            if (_currentItem?.SourceId == sourceId)
            {
                _currentItem = ev;
                _currentTrack = null;
            }
            if (recordInFeed) AddRecentLocked(ev);
            if (full is not null)
            {
                if (full.TaskKind == taskKind)
                {
                    full.DoneItems = _doneItems;
                    full.TotalItems = _totalItems;
                }
                if (full.CurrentItem?.SourceId == sourceId)
                {
                    full.CurrentItem = ev;
                    full.CurrentTrack = null;
                }
                if (recordInFeed) AddRecentToLocked(full.Recent, ev);
            }
        }
        if (ev is not null) Broadcast(ev);
    }

    /// <summary>
    /// 缓存命中直接跳过某部影片时，最多每 120ms 推一次总进度，避免数百个已缓存片源瞬间刷爆事件流。
    /// </summary>
    internal static void ProgressTick(string taskKind, int doneItems, int totalItems)
    {
        long now = Environment.TickCount64;
        ScanEvent? ev = null;
        lock (Gate)
        {
            long runId = CurrentRunId.Value;
            var full = FindFullRunLocked(runId);
            if (!CanEmitLocked())
            {
                if (full is not null && full.TaskKind == taskKind)
                {
                    full.DoneItems = doneItems;
                    full.TotalItems = Math.Max(full.TotalItems, totalItems);
                }
                return;
            }
            if (!_active || _taskKind != taskKind) return;
            _doneItems = doneItems;
            _totalItems = Math.Max(_totalItems, totalItems);
            if (full is not null && full.TaskKind == taskKind)
            {
                full.DoneItems = _doneItems;
                full.TotalItems = _totalItems;
            }
            if (now - _lastSkipTick < 120 && doneItems < _totalItems) return;
            _lastSkipTick = now;
            ev = NextLocked("progress", taskKind, doneItems: _doneItems, totalItems: _totalItems);
        }
        if (ev is not null) Broadcast(ev);
    }

    private static Snapshot CaptureSnapshotLocked() => new(
        _active,
        _taskKind,
        _doneItems,
        _totalItems,
        _currentItem,
        _currentTrack,
        Recent.ToArray());

    private static void AddRecentLocked(ScanEvent ev) => AddRecentToLocked(Recent, ev);

    private static void AddRecentToLocked(LinkedList<ScanEvent> target, ScanEvent ev)
    {
        target.AddFirst(ev);
        while (target.Count > MaxRecentEvents) target.RemoveLast();
    }

    private static ScanEvent NextLocked(
        string type,
        string taskKind,
        Guid? posterId = null,
        Guid? sourceId = null,
        Guid? imageId = null,
        string? title = null,
        string? file = null,
        int doneItems = 0,
        int totalItems = 0,
        int? trackIndex = null,
        int trackDone = 0,
        int trackTotal = 0,
        string? codec = null,
        string? phase = null,
        string? detectedTitle = null,
        string? effects = null,
        string? status = null,
        bool reused = false,
        string? detail = null,
        int? detectedCount = null,
        int? effectsCount = null,
        int? issueCount = null,
        string? subtitleState = null,
        string? discState = null,
        string? dolbyVisionLabel = null) => new(
            ++_sequence,
            DateTime.Now.ToString("HH:mm:ss"),
            type,
            taskKind,
            posterId,
            sourceId,
            imageId,
            title,
            file,
            doneItems,
            totalItems,
            trackIndex,
            trackDone,
            trackTotal,
            codec,
            phase,
            detectedTitle,
            effects,
            status,
            reused,
            detail,
            detectedCount,
            effectsCount,
            issueCount,
            subtitleState,
            discState,
            dolbyVisionLabel);

    private static void Broadcast(ScanEvent ev)
    {
        foreach (var (_, channel) in Subscribers)
            channel.Writer.TryWrite(ev);
    }
}
