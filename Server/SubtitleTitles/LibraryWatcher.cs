using System.Collections.Concurrent;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MaftySubtitleTitles;

/// <summary>
/// 向 Jellyfin 容器注册后台增量监听服务。
/// </summary>
public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHostedService<LibraryWatcher>();
    }
}

/// <summary>
/// 监听媒体库入库与更新事件，经防抖合并后在后台低并发执行新增/变更条目的纯只读字幕与蓝光增量识别。
/// </summary>
internal sealed class LibraryWatcher(
    ILibraryManager library,
    IMediaEncoder encoder,
    IMediaStreamRepository repository,
    IApplicationPaths paths,
    ILoggerFactory loggerFactory) : IHostedService
{
    private readonly ILogger<LibraryWatcher> _log = loggerFactory.CreateLogger<LibraryWatcher>();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _pending = new();
    private CancellationTokenSource? _cts;
    private Task? _worker;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        library.ItemAdded += OnItemChanged;
        library.ItemUpdated += OnItemChanged;
        _cts = new CancellationTokenSource();
        _worker = Task.Run(() => ProcessLoopAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        library.ItemAdded -= OnItemChanged;
        library.ItemUpdated -= OnItemChanged;
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            if (_worker is not null)
            {
                try { await _worker.WaitAsync(cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
            _cts.Dispose();
            _cts = null;
        }
    }

    private void OnItemChanged(object? sender, ItemChangeEventArgs args)
    {
        var plugin = Plugin.Instance;
        if (plugin is null || !plugin.Configuration.AutoScanOnLibraryChange) return;
        var item = args.Item;
        if (item is null || item.IsVirtualItem || item is not (Movie or Episode)) return;
        var selected = plugin.Configuration.LibraryIds;
        if (selected.Length == 0 || !item.GetAncestorIds().Any(id => Array.IndexOf(selected, id) >= 0)) return;

        int delay = Math.Clamp(plugin.Configuration.AutoScanDelaySeconds, 15, 600);
        _pending[item.Id] = DateTimeOffset.UtcNow.AddSeconds(delay);
    }

    private async Task ProcessLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try
            {
                var plugin = Plugin.Instance;
                if (plugin is null || !plugin.Configuration.AutoScanOnLibraryChange)
                {
                    _pending.Clear();
                    continue;
                }
                if (_pending.IsEmpty) continue;

                var now = DateTimeOffset.UtcNow;
                foreach (var entry in _pending.ToArray())
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry.Value > now) continue;
                    if (ScanCoordinator.IsFullSubtitleScanRunning || ScanCoordinator.IsFullDiscScanRunning) break;
                    if (!_pending.TryRemove(entry.Key, out var scheduledAt)) continue;
                    if (scheduledAt > DateTimeOffset.UtcNow)
                    {
                        // 在取出前又收到新事件重置了防抖时间，放回队列继续等待。
                        _pending.TryAdd(entry.Key, scheduledAt);
                        continue;
                    }
                    try
                    {
                        await ProcessItemAsync(entry.Key, plugin, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _log.LogWarning(ex, "Auto scan item failed: {ItemId}", entry.Key);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 顶层兜底防止偶发 I/O 或数据库锁异常永久终止后台自动增量扫描循环。
                _log.LogWarning(ex, "Auto scan loop tick failed");
            }
        }
    }

    private async Task ProcessItemAsync(Guid itemId, Plugin plugin, CancellationToken ct)
    {
        var config = plugin.Configuration;
        var selected = config.LibraryIds;
        if (selected.Length == 0 || library.GetItemById(itemId) is not { } item
            || item.IsVirtualItem || item is not (Movie or Episode)
            || !item.GetAncestorIds().Any(id => Array.IndexOf(selected, id) >= 0))
            return;

        var sources = item.GetMediaSources(false);
        var scanTask = new ScanTask(library, encoder, repository, paths, loggerFactory.CreateLogger<ScanTask>());
        var discStore = new DiscEditionStore(paths.DataPath);
        var autoConfig = new PluginConfiguration
        {
            LibraryIds = config.LibraryIds,
            EnableBitmapOcr = config.EnableBitmapOcr,
            ReuseSeasonSubtitles = false,
            AutoScanOnLibraryChange = config.AutoScanOnLibraryChange,
            AutoScanDelaySeconds = config.AutoScanDelaySeconds,
        };

        foreach (var source in sources)
        {
            ct.ThrowIfCancellationRequested();
            if (!Guid.TryParse(source.Id, out var sourceId) || source.Path is not { } path) continue;

            if (plugin.Tools.Available && (!autoConfig.EnableBitmapOcr || plugin.Tools.BitmapAvailable))
            {
                try
                {
                    await scanTask.ScanSingleSourceAsync(item, sourceId, autoConfig, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogWarning(ex, "Auto subtitle scan failed: {Title} [{File}, source {SourceId}]",
                        item.Name, Path.GetFileName(path), sourceId);
                }
            }

            if (DiscVolume.IsDisc(path))
            {
                try
                {
                    await ScanCoordinator.WithDiscLockAsync(sourceId, () =>
                        discStore.Scan(encoder.ProbePath, path, sourceId, (playlist, status, profile, layer) =>
                            _log.LogInformation("Auto Blu-ray scan: {Title} [{File}, source {SourceId}, {Playlist}] – {Status}, Dolby Vision profile {Profile} ({Layer})",
                                item.Name, Path.GetFileName(path), sourceId, playlist, status, profile, layer ?? "—"), ct),
                        ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogWarning(ex, "Auto Blu-ray probe failed: {Title} [{File}, source {SourceId}]",
                        item.Name, Path.GetFileName(path), sourceId);
                }
            }
        }
    }
}
