using System.Text.Json;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MaftySubtitleTitles;

[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("MaftySubtitleTitles/Results")]
public sealed class PreviewController(
    IApplicationPaths paths,
    ILibraryManager library,
    IMediaStreamRepository repository,
    IMediaEncoder encoder,
    ILoggerFactory loggerFactory) : ControllerBase
{
    public sealed record Source(Guid Id, string Name, string? File, int? Season, int? Episode,
        bool HasSubtitleResult, Guid? DiscItemId = null, bool HasDiscResult = false);
    public sealed record Poster(Guid Id, string Name, int? Year, Guid? ImageId, bool IsSeries, Source[] Sources,
        int ScannedSources, int TotalSources, int DiscScanned, int DiscTotal);
    public sealed record Catalog(bool TextAvailable, bool BitmapAvailable, Poster[] Posters,
        int TotalSources, int ScannedSources, int TotalDiscs, int ScannedDiscs);
    public sealed record Subtitle(int Index, string Codec, string? Current, string? DetectedTitle,
        string Status, bool Reused, string? Effects, string? Reason);

    [HttpGet]
    public Catalog Get(CancellationToken ct)
    {
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("Plugin not initialized");
        var selected = plugin.Configuration.LibraryIds.ToHashSet();
        Dictionary<Guid, (BaseItem Item, bool IsSeries, Dictionary<Guid, Source> Sources)> groups = [];
        var scannedSubtitles = ReadScannedIds(StateFolder);
        var scannedDiscs = ReadScannedIds(DiscStateFolder);

        if (selected.Count != 0)
        {
            var query = new InternalItemsQuery
            {
                AncestorIds = selected.ToArray(),
                Recursive = true,
                IsVirtualItem = false,
                IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
                Limit = 200,
            };
            var seen = new HashSet<Guid>();
            int start = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                query.StartIndex = start;
                var items = library.GetItemList(query);
                if (items.Count == 0) break;
                foreach (var item in items)
                {
                    ct.ThrowIfCancellationRequested();
                    foreach (var source in item.GetMediaSources(false))
                    {
                        if (!Guid.TryParse(source.Id, out var id) || !seen.Add(id)) continue;
                        var version = id != item.Id && library.GetItemById(id) is Video video
                            && video.GetAncestorIds().Any(selected.Contains) ? video : item;
                        bool isDisc = DiscVolume.IsDisc(source.Path);
                        AddSource(
                            version,
                            id,
                            source.Path,
                            hasSubtitleResult: scannedSubtitles.Contains(id),
                            discItemId: isDisc ? item.Id : null,
                            hasDiscResult: isDisc && scannedDiscs.Contains(id));
                    }
                }
                start += items.Count;
            }
        }

        int totalSources = 0, totalScanned = 0, totalDiscs = 0, discScannedAll = 0;
        var posters = groups.Values
            .OrderBy(group => group.Item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(group => group.Item.ProductionYear ?? 0)
            .Select(group =>
            {
                var orderedSources = group.Sources.Values
                    .OrderBy(source => source.Season ?? int.MaxValue)
                    .ThenBy(source => source.Episode ?? int.MaxValue)
                    .ThenBy(source => source.File, StringComparer.Ordinal)
                    .ToArray();
                int scanned = orderedSources.Count(s => s.HasSubtitleResult);
                int discTotal = orderedSources.Count(s => s.DiscItemId is not null);
                int discScanned = orderedSources.Count(s => s.HasDiscResult);
                totalSources += orderedSources.Length;
                totalScanned += scanned;
                totalDiscs += discTotal;
                discScannedAll += discScanned;
                return new Poster(
                    group.Item.Id,
                    group.Item.Name,
                    group.Item.ProductionYear,
                    group.Item.HasImage(ImageType.Primary) ? group.Item.Id : null,
                    group.IsSeries,
                    orderedSources,
                    scanned,
                    orderedSources.Length,
                    discScanned,
                    discTotal);
            })
            .ToArray();
        return new(plugin.Tools.Available, plugin.Tools.BitmapAvailable, posters,
            totalSources, totalScanned, totalDiscs, discScannedAll);

        void AddSource(BaseItem item, Guid id, string? path, bool hasSubtitleResult, Guid? discItemId = null, bool hasDiscResult = false)
        {
            var episode = item as Episode;
            var poster = episode?.Series ?? (item is Video { PrimaryVersionId: { } primaryId }
                ? library.GetItemById(primaryId) ?? item : item);
            if (!groups.TryGetValue(poster.Id, out var group))
                groups.Add(poster.Id, group = (poster, episode is not null, []));
            group.Sources[id] = group.Sources.TryGetValue(id, out var existing)
                ? existing with
                {
                    HasSubtitleResult = existing.HasSubtitleResult || hasSubtitleResult,
                    DiscItemId = existing.DiscItemId ?? discItemId,
                    HasDiscResult = existing.HasDiscResult || hasDiscResult,
                }
                : new(id, item.Name, Path.GetFileName(path), episode?.ParentIndexNumber,
                    episode is null ? null : EpisodeNumber.Resolve(episode, path), hasSubtitleResult, discItemId, hasDiscResult);
        }

        static HashSet<Guid> ReadScannedIds(string folder)
        {
            var ids = new HashSet<Guid>();
            if (!Directory.Exists(folder)) return ids;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.json"))
            {
                if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out var id))
                    ids.Add(id);
            }
            return ids;
        }
    }

    [HttpGet("{sourceId:guid}")]
    public async Task<ActionResult<Subtitle[]>> GetTracks(Guid sourceId, CancellationToken ct)
    {
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("Plugin not initialized");
        var selected = plugin.Configuration.LibraryIds.ToHashSet();
        if (selected.Count == 0 || library.GetItemById(sourceId) is not { } item
            || !item.GetAncestorIds().Any(selected.Contains)) return NotFound();
        var path = Path.Combine(StateFolder, sourceId.ToString("N") + ".json");
        FileStream file;
        try { file = System.IO.File.OpenRead(path); }
        catch (FileNotFoundException) { return NotFound(); }
        catch (DirectoryNotFoundException) { return NotFound(); }
        await using var opened = file;
        var record = await JsonSerializer.DeserializeAsync<ScanTask.ScanRecord>(opened, cancellationToken: ct).ConfigureAwait(false);
        if (record is null) return NotFound();
        var streams = repository.GetMediaStreams(new MediaStreamQuery { ItemId = sourceId });
        return DescribeAllTracks(record, streams);
    }

    [HttpGet("{itemId:guid}/{sourceId:guid}/Disc")]
    public async Task<ActionResult<DiscEditionCatalog>> GetDisc(Guid itemId, Guid sourceId, CancellationToken ct)
    {
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("Plugin not initialized");
        var selected = plugin.Configuration.LibraryIds.ToHashSet();
        if (selected.Count == 0 || library.GetItemById(itemId) is not { } item
            || !item.GetAncestorIds().Any(selected.Contains)) return NotFound();
        var source = item.GetMediaSources(false).FirstOrDefault(source => Guid.TryParse(source.Id, out var id) && id == sourceId);
        if (source?.Path is not { } path || !DiscVolume.IsDisc(path)) return NotFound();
        return await new DiscEditionStore(paths.DataPath).Describe(path, sourceId, ct).ConfigureAwait(false);
    }

    [HttpPost("{sourceId:guid}/Scan")]
    public async Task<ActionResult<Subtitle[]>> ScanSource(Guid sourceId, CancellationToken ct = default)
    {
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("Plugin not initialized");
        var selected = plugin.Configuration.LibraryIds.ToHashSet();
        if (selected.Count == 0 || library.GetItemById(sourceId) is not { } item
            || !item.GetAncestorIds().Any(selected.Contains)) return NotFound();
        var baseConfig = plugin.Configuration;
        var singleConfig = new PluginConfiguration
        {
            LibraryIds = baseConfig.LibraryIds,
            EnableBitmapOcr = baseConfig.EnableBitmapOcr,
            ReuseSeasonSubtitles = false,
            AutoScanOnLibraryChange = baseConfig.AutoScanOnLibraryChange,
            AutoScanDelaySeconds = baseConfig.AutoScanDelaySeconds,
        };
        var task = new ScanTask(library, encoder, repository, paths, loggerFactory.CreateLogger<ScanTask>());
        bool ok = await task.ScanSingleSourceAsync(item, sourceId, singleConfig, ct).ConfigureAwait(false);
        if (!ok) return NotFound();
        var refreshed = await GetTracks(sourceId, ct).ConfigureAwait(false);
        return refreshed.Result is NotFoundResult ? Array.Empty<Subtitle>() : refreshed;
    }

    [HttpPost("{itemId:guid}/{sourceId:guid}/Disc/Scan")]
    public async Task<ActionResult<DiscEditionCatalog>> ScanDisc(Guid itemId, Guid sourceId, CancellationToken ct)
    {
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("Plugin not initialized");
        var selected = plugin.Configuration.LibraryIds.ToHashSet();
        if (selected.Count == 0 || library.GetItemById(itemId) is not { } item
            || !item.GetAncestorIds().Any(selected.Contains)) return NotFound();
        var source = item.GetMediaSources(false).FirstOrDefault(s => Guid.TryParse(s.Id, out var id) && id == sourceId);
        if (source?.Path is not { } path || !DiscVolume.IsDisc(path)) return NotFound();
        var store = new DiscEditionStore(paths.DataPath);
        var log = loggerFactory.CreateLogger<DiscScanTask>();
        await ScanCoordinator.WithDiscLockAsync(sourceId, () =>
            store.Scan(encoder.ProbePath, path, sourceId, (playlist, status, profile, layer) =>
                log.LogInformation("Blu-ray single scan: {Title} [{File}, source {SourceId}, {Playlist}] – {Status}, Dolby Vision profile {Profile} ({Layer})",
                    item.Name, Path.GetFileName(path), sourceId, playlist, status, profile, layer ?? "—"), ct), ct).ConfigureAwait(false);
        return await store.Describe(path, sourceId, ct).ConfigureAwait(false);
    }

    internal static Subtitle[] DescribeAllTracks(ScanTask.ScanRecord record, IEnumerable<MediaStream> streams)
    {
        var described = streams.Where(stream => stream.Type == MediaStreamType.Subtitle)
            .OrderBy(stream => stream.Index)
            .Select(stream => DescribeTrack(record, stream))
            .ToArray();
        var resolvedTitles = TitleRules.Disambiguate(described
            .Select(row => (row.Index, row.DetectedTitle, row.Current))
            .ToArray());
        for (int i = 0; i < described.Length; i++)
        {
            var row = described[i];
            if (resolvedTitles.TryGetValue(row.Index, out var finalTitle) && finalTitle != row.DetectedTitle)
                described[i] = row with { DetectedTitle = finalTitle };
        }
        return described;
    }

    internal static Subtitle DescribeTrack(ScanTask.ScanRecord record, MediaStream stream)
    {
        var codec = stream.Codec ?? "";
        var current = stream.Title;
        var format = ScanTask.SubtitleFormat(stream.Codec);
        var reason = (format is null ? null : record.SourceIssue)
            ?? record.Issues?.FirstOrDefault(issue => issue.Index == stream.Index && issue.Codec == stream.Codec)?.Reason
            ?? (format is null ? "unsupported" : null);
        if (reason is not null)
        {
            var issueStatus = reason is "bitmapDisabled" or "bitmapLanguageSkipped" or "missingDuration" or "unsupported" ? "skipped" : "failed";
            return new Subtitle(stream.Index, codec, current, null, issueStatus, false, DescribeEffects(codec, null), reason);
        }

        var track = Array.Find(record.Tracks, edit => edit.Index == stream.Index && edit.Codec == stream.Codec);
        if (track is null)
            return new Subtitle(stream.Index, codec, current, null, "notScanned", false, DescribeEffects(codec, null), null);

        bool insufficient = track.Effect is null || track.BitmapInconclusive;
        // 统一按识别出的语种实时生成干净语言名，确保历史缓存升级后也能立即返回纯语言标题。
        var detectedTitle = insufficient ? null : TitleRules.FormatTitle(track.Language, track.Languages);
        bool hasAnyResult = detectedTitle is not null || track.Effect == AssEffects.Full;
        var status = insufficient || !hasAnyResult ? "insufficient" : "detected";
        return new Subtitle(stream.Index, codec, current, detectedTitle, status, track.Reused, DescribeEffects(codec, track.Effect), null);
    }

    internal static string? DescribeEffects(string? codec, AssEffects? effect) => ScanTask.SubtitleFormat(codec) switch
    {
        "ass" => effect?.ToString() ?? "NotChecked",
        "sup" or "dvd" or "dvb" or "xsub" => effect == AssEffects.Full ? "Full" : "NotChecked",
        _ => null,
    };

    private string StateFolder => Path.Combine(paths.DataPath, ScanTask.StateDirectory);
    private string DiscStateFolder => Path.Combine(paths.DataPath, DiscEditionStore.StateDirectory);
}
