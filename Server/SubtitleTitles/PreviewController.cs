using System.Collections.Concurrent;
using System.Text;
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
using Microsoft.AspNetCore.Http;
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
    private readonly record struct SubtitleCacheSummary(
        bool HasIssue,
        int DetectedCount,
        int EffectsCount,
        int IssueCount);

    private readonly record struct DiscCacheSummary(
        string State,
        string? DolbyVisionLabel);

    private static readonly ConcurrentDictionary<string, (long Ticks, SubtitleCacheSummary Summary)> SubtitleSummaryCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, (long Ticks, DiscCacheSummary Summary)> DiscSummaryCache = new(StringComparer.Ordinal);

    public sealed record Source(
        Guid Id,
        string Name,
        string? File,
        int? Season,
        int? Episode,
        bool HasSubtitleResult,
        Guid? DiscItemId = null,
        bool HasDiscResult = false,
        int SubtitleCount = 0,
        string SubtitleState = "pending",
        int DetectedCount = 0,
        int EffectsCount = 0,
        int IssueCount = 0,
        string? DiscState = null,
        string? DolbyVisionLabel = null);

    public sealed record Poster(
        Guid Id,
        string Name,
        int? Year,
        Guid? ImageId,
        bool IsSeries,
        Source[] Sources,
        int SubtitleSourcesScanned,
        int SubtitleSourcesTotal,
        int EffectsTracks,
        int IssueSources,
        int DiscScanned,
        int DiscTotal,
        string? DolbyVisionLabel);

    public sealed record Catalog(
        bool TextAvailable,
        bool BitmapAvailable,
        Poster[] Posters,
        int SubtitleSourcesTotal,
        int SubtitleSourcesScanned,
        int EffectsTracks,
        int EffectsTitles,
        int DiscTotal,
        int DiscScanned,
        int DiscDolbyVision,
        int IssueTitles);

    public sealed record Subtitle(int Index, string Codec, string? Current, string? DetectedTitle,
        string Status, bool Reused, string? Effects, string? Reason);

    [HttpGet]
    public Catalog Get(CancellationToken ct)
    {
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("Plugin not initialized");
        var selected = plugin.Configuration.LibraryIds.ToHashSet();
        Dictionary<Guid, (BaseItem Item, bool IsSeries, Dictionary<Guid, Source> Sources)> groups = [];
        var subtitleSummaries = ReadSubtitleSummaries(StateFolder, ct);
        var discSummaries = ReadDiscSummaries(DiscStateFolder, ct);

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
                        int subtitleCount = source.MediaStreams?.Count(s => s.Type == MediaStreamType.Subtitle) ?? 0;
                        bool hasSubRecord = subtitleSummaries.TryGetValue(id, out var subSummary);
                        string subState = subtitleCount == 0 && !hasSubRecord
                            ? "none"
                            : !hasSubRecord
                                ? "pending"
                                : subSummary.HasIssue ? "issue" : "ok";
                        DiscCacheSummary discSummary = default;
                        bool hasDiscRecord = isDisc && discSummaries.TryGetValue(id, out discSummary);
                        string? discState = isDisc ? (hasDiscRecord ? discSummary.State : "pending") : null;
                        string? dvLabel = hasDiscRecord ? discSummary.DolbyVisionLabel : null;

                        AddSource(
                            version,
                            id,
                            source.Path,
                            hasSubtitleResult: hasSubRecord,
                            discItemId: isDisc ? item.Id : null,
                            hasDiscResult: hasDiscRecord,
                            subtitleCount: subtitleCount,
                            subtitleState: subState,
                            detectedCount: hasSubRecord ? subSummary.DetectedCount : 0,
                            effectsCount: hasSubRecord ? subSummary.EffectsCount : 0,
                            issueCount: hasSubRecord ? subSummary.IssueCount : 0,
                            discState: discState,
                            dolbyVisionLabel: dvLabel);
                    }
                }
                start += items.Count;
            }
        }

        int totalSubSources = 0, scannedSubSources = 0, totalEffectsTracks = 0, effectsTitles = 0;
        int totalDiscs = 0, scannedDiscs = 0, dvDiscs = 0, issueTitles = 0;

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
                int subTotal = orderedSources.Count(s => s.SubtitleState != "none");
                int subScanned = orderedSources.Count(s => s.SubtitleState is "ok" or "issue");
                int fxTracks = orderedSources.Sum(s => s.EffectsCount);
                int issues = orderedSources.Count(s => s.SubtitleState == "issue" || s.DiscState is "failed" or "unknown");
                int discTotal = orderedSources.Count(s => s.DiscItemId is not null);
                int discScanned = orderedSources.Count(s => s.HasDiscResult);
                string? posterDv = orderedSources.Select(s => s.DolbyVisionLabel).FirstOrDefault(l => !string.IsNullOrEmpty(l));

                totalSubSources += subTotal;
                scannedSubSources += subScanned;
                totalEffectsTracks += fxTracks;
                if (fxTracks > 0) effectsTitles++;
                totalDiscs += discTotal;
                scannedDiscs += discScanned;
                dvDiscs += orderedSources.Count(s => s.DiscState == "dv");
                if (issues > 0) issueTitles++;

                return new Poster(
                    group.Item.Id,
                    group.Item.Name,
                    group.Item.ProductionYear,
                    group.Item.HasImage(ImageType.Primary) ? group.Item.Id : null,
                    group.IsSeries,
                    orderedSources,
                    subScanned,
                    subTotal,
                    fxTracks,
                    issues,
                    discScanned,
                    discTotal,
                    posterDv);
            })
            .ToArray();

        return new(
            plugin.Tools.Available,
            plugin.Tools.BitmapAvailable,
            posters,
            totalSubSources,
            scannedSubSources,
            totalEffectsTracks,
            effectsTitles,
            totalDiscs,
            scannedDiscs,
            dvDiscs,
            issueTitles);

        void AddSource(
            BaseItem item,
            Guid id,
            string? path,
            bool hasSubtitleResult,
            Guid? discItemId,
            bool hasDiscResult,
            int subtitleCount,
            string subtitleState,
            int detectedCount,
            int effectsCount,
            int issueCount,
            string? discState,
            string? dolbyVisionLabel)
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
                    SubtitleCount = Math.Max(existing.SubtitleCount, subtitleCount),
                    SubtitleState = existing.SubtitleState is "ok" or "issue" ? existing.SubtitleState : subtitleState,
                    DetectedCount = Math.Max(existing.DetectedCount, detectedCount),
                    EffectsCount = Math.Max(existing.EffectsCount, effectsCount),
                    IssueCount = Math.Max(existing.IssueCount, issueCount),
                    DiscState = existing.DiscState ?? discState,
                    DolbyVisionLabel = existing.DolbyVisionLabel ?? dolbyVisionLabel,
                }
                : new(
                    id,
                    item.Name,
                    Path.GetFileName(path),
                    episode?.ParentIndexNumber,
                    episode is null ? null : EpisodeNumber.Resolve(episode, path),
                    hasSubtitleResult,
                    discItemId,
                    hasDiscResult,
                    subtitleCount,
                    subtitleState,
                    detectedCount,
                    effectsCount,
                    issueCount,
                    discState,
                    dolbyVisionLabel);
        }
    }

    [HttpGet("Live")]
    public ScanProgressHub.Snapshot GetLive() => ScanProgressHub.GetSnapshot();

    /// <summary>
    /// 基于 Server-Sent Events（SSE）的零轮询实时事件流：连上即推送当前快照，后续每当切换影片、
    /// 切换轨道或产出新结果时立即推送，无变化不刷请求。
    /// </summary>
    [HttpGet("Events")]
    public async Task StreamEvents(CancellationToken ct)
    {
        Response.StatusCode = StatusCodes.Status200OK;
        Response.Headers.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers.CacheControl = "no-cache, no-store";
        Response.Headers["X-Accel-Buffering"] = "no";

        var (subId, reader, initial) = ScanProgressHub.Subscribe();
        try
        {
            await WriteSseAsync("snapshot", initial, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                pingCts.CancelAfter(TimeSpan.FromSeconds(20));
                bool ready;
                try
                {
                    ready = await reader.WaitToReadAsync(pingCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await Response.Body.WriteAsync(": ping\n\n"u8.ToArray(), ct).ConfigureAwait(false);
                    await Response.Body.FlushAsync(ct).ConfigureAwait(false);
                    continue;
                }
                if (!ready) break;
                while (reader.TryRead(out var ev))
                    await WriteSseAsync("update", ev, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            ScanProgressHub.Unsubscribe(subId);
        }
    }

    private async Task WriteSseAsync<T>(string eventName, T payload, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload);
        var bytes = Encoding.UTF8.GetBytes($"event: {eventName}\ndata: {json}\n\n");
        await Response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
        await Response.Body.FlushAsync(ct).ConfigureAwait(false);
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
        ScanTask.ScanRecord? record;
        try
        {
            record = await JsonSerializer.DeserializeAsync<ScanTask.ScanRecord>(opened, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            // 缓存 JSON 损坏时返回故障态而非 500，与总览页「需关注」状态保持闭环。
            record = new ScanTask.ScanRecord("", [], SourceIssue: "scanFailed");
        }
        if (record is null) return NotFound();
        var streams = repository.GetMediaStreams(new MediaStreamQuery { ItemId = sourceId });
        var effective = ResolveEffectiveRecord(record, item.Path, streams, item.Path is not null && DiscVolume.IsDisc(item.Path));
        return DescribeAllTracks(effective, streams);
    }

    /// 校验管理页抽屉展示用的扫描记录：
    /// 磁盘文件已替换时丢弃过期识别结果，但保留 SourceIssue 与无指纹跳过/故障原因，避免「需关注」片源点开变成无原因的「未扫描」。
    internal static ScanTask.ScanRecord ResolveEffectiveRecord(
        ScanTask.ScanRecord record, string? sourcePath, IReadOnlyList<MediaStream> streams, bool isDisc)
    {
        if (ScanTask.IsRecordFresh(record, sourcePath, streams, isDisc))
            return record;
        bool keepDiagnostics = record.SourceIssue is not null
            || (string.IsNullOrEmpty(record.Fingerprint) && record.Issues is { Length: > 0 });
        return keepDiagnostics
            ? record with { Tracks = [] }
            : new ScanTask.ScanRecord("", []);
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
        if (!ok)
            return plugin.Tools.Available ? NotFound() : StatusCode(StatusCodes.Status422UnprocessableEntity, "Bundled subtitle tools unavailable.");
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
        var poster = item is Video { PrimaryVersionId: { } primaryId } ? library.GetItemById(primaryId) ?? item : item;
        Guid? imageId = poster.HasImage(ImageType.Primary) ? poster.Id : null;
        var fileName = Path.GetFileName(path);
        var runScope = ScanProgressHub.BeginStandaloneRun("disc", 1);
        ScanProgressHub.ItemStarted("disc", poster.Id, sourceId, imageId, item.Name, fileName, 0, 0, 1, "discProbe");
        string? bestDv = null;
        string discState = "no-dv";
        string finishStatus = "Completed";
        try
        {
            await ScanCoordinator.WithDiscLockAsync(sourceId, () =>
                store.Scan(encoder.ProbePath, path, sourceId, (playlist, status, profile, layer) =>
                {
                    log.LogInformation("Blu-ray single scan: {Title} [{File}, source {SourceId}, {Playlist}] – {Status}, Dolby Vision profile {Profile} ({Layer})",
                        item.Name, fileName, sourceId, playlist, status, profile, layer ?? "—");
                    if (status == "confirmed")
                    {
                        discState = "dv";
                        bestDv = profile is int pf ? (string.IsNullOrEmpty(layer) ? $"DV P{pf}" : $"DV P{pf} {layer}") : "DV";
                    }
                    else if (status == "failed" && discState != "dv") discState = "failed";
                    else if (status == "unknown" && discState == "no-dv") discState = "unknown";
                    ScanProgressHub.TrackDone("disc", poster.Id, sourceId, item.Name, fileName, null, 0, 0, "BD",
                        bestDv ?? (status == "no-enhancement-layer" ? "无杜比视界增强层" : status), null, status, detail: playlist);
                }, ct), ct).ConfigureAwait(false);
            ScanProgressHub.ItemDone("disc", poster.Id, sourceId, imageId, item.Name, fileName, 1, 1,
                discState: discState, dolbyVisionLabel: bestDv);
            return await store.Describe(path, sourceId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            finishStatus = "Cancelled";
            throw;
        }
        catch
        {
            finishStatus = "Failed";
            throw;
        }
        finally
        {
            ScanProgressHub.EndRun(runScope, "disc", finishStatus, 1, 1);
        }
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
            var issueStatus = reason is "bitmapDisabled" or "bitmapLanguageSkipped" or "discPlaylistUnused" or "missingDuration" or "unsupported" ? "skipped" : "failed";
            return new Subtitle(stream.Index, codec, current, null, issueStatus, false, DescribeEffects(codec, null), reason);
        }

        var track = Array.Find(record.Tracks, edit => edit.Index == stream.Index && edit.Codec == stream.Codec);
        if (track is null)
            return new Subtitle(stream.Index, codec, current, null, "notScanned", false, DescribeEffects(codec, null), null);

        bool insufficient = track.Effect is null || track.BitmapInconclusive;
        // 统一按识别出的语种实时生成干净语言名，确保历史缓存升级后也能立即返回纯语言标题。
        var detectedTitle = insufficient ? null : TitleRules.FormatTitle(track.Language, track.Languages);
        bool hasAnyResult = detectedTitle is not null || track.Effect == AssEffects.Full;
        // 纯特效但无语言结论的位图轨仍标记为 detected（DetectedTitle 为 null、Effects 为 Full），确保客户端收到 FX 标记。
        var status = hasAnyResult ? "detected" : "insufficient";
        return new Subtitle(stream.Index, codec, current, detectedTitle, status, track.Reused, DescribeEffects(codec, track.Effect), null);
    }

    internal static string? DescribeEffects(string? codec, AssEffects? effect) => ScanTask.SubtitleFormat(codec) switch
    {
        "ass" => effect?.ToString() ?? "NotChecked",
        "sup" or "dvd" or "dvb" or "xsub" => effect == AssEffects.Full ? "Full" : "NotChecked",
        _ => null,
    };

    private static Dictionary<Guid, SubtitleCacheSummary> ReadSubtitleSummaries(string folder, CancellationToken ct)
    {
        var results = new Dictionary<Guid, SubtitleCacheSummary>();
        if (!Directory.Exists(folder)) return results;
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.json"))
        {
            ct.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out var id)) continue;
            long ticks = file.LastWriteTimeUtc.Ticks;
            if (SubtitleSummaryCache.TryGetValue(file.FullName, out var cached) && cached.Ticks == ticks)
            {
                results[id] = cached.Summary;
                continue;
            }
            var summary = ParseSubtitleSummary(file.FullName);
            SubtitleSummaryCache[file.FullName] = (ticks, summary);
            results[id] = summary;
        }
        return results;
    }

    private static SubtitleCacheSummary ParseSubtitleSummary(string path)
    {
        try
        {
            using var stream = System.IO.File.OpenRead(path);
            var record = JsonSerializer.Deserialize<ScanTask.ScanRecord>(stream);
            if (record is null) return new(true, 0, 0, 1);
            int failedIssues = 0;
            if (record.SourceIssue is not null && record.SourceIssue != "bitmapDisabled")
                failedIssues++;
            if (record.Issues is { Length: > 0 })
            {
                foreach (var issue in record.Issues)
                {
                    if (issue.Reason is not ("bitmapDisabled" or "bitmapLanguageSkipped" or "discPlaylistUnused" or "missingDuration" or "unsupported"))
                        failedIssues++;
                }
            }
            int detected = 0, effects = 0, inconclusive = 0;
            foreach (var track in record.Tracks)
            {
                bool hasLang = !track.BitmapInconclusive && TitleRules.FormatTitle(track.Language, track.Languages) is not null;
                bool hasFx = track.Effect == AssEffects.Full;
                if (hasLang) detected++;
                if (hasFx) effects++;
                if (!hasLang && !hasFx) inconclusive++;
            }
            // 只要存在明确失败，或该片源全部已扫轨道均无有效结论时标为需关注。
            int issueCount = failedIssues + (detected == 0 && effects == 0 && inconclusive > 0 ? inconclusive : 0);
            return new(issueCount > 0, detected, effects, issueCount);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new(true, 0, 0, 1);
        }
    }

    private static Dictionary<Guid, DiscCacheSummary> ReadDiscSummaries(string folder, CancellationToken ct)
    {
        var results = new Dictionary<Guid, DiscCacheSummary>();
        if (!Directory.Exists(folder)) return results;
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.json"))
        {
            ct.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out var id)) continue;
            long ticks = file.LastWriteTimeUtc.Ticks;
            if (DiscSummaryCache.TryGetValue(file.FullName, out var cached) && cached.Ticks == ticks)
            {
                results[id] = cached.Summary;
                continue;
            }
            var summary = ParseDiscSummary(file.FullName);
            DiscSummaryCache[file.FullName] = (ticks, summary);
            results[id] = summary;
        }
        return results;
    }

    private static DiscCacheSummary ParseDiscSummary(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(System.IO.File.ReadAllText(path));
            JsonElement probes;
            HashSet<string>? validPlaylists = null;
            if (doc.RootElement.TryGetProperty("Probes", out var wrapped) && wrapped.ValueKind == JsonValueKind.Object)
            {
                probes = wrapped;
                if (doc.RootElement.TryGetProperty("Editions", out var editionsEl) && editionsEl.ValueKind == JsonValueKind.Array)
                {
                    validPlaylists = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var ed in editionsEl.EnumerateArray())
                    {
                        if (ed.TryGetProperty("Playlist", out var pl) && pl.GetString() is { Length: > 0 } name)
                            validPlaylists.Add(name);
                    }
                }
            }
            else
            {
                probes = doc.RootElement;
            }

            string? bestDv = null;
            bool anyProbe = false, anyNoEl = false, anyFailed = false, anyUnknown = false;
            foreach (var entry in probes.EnumerateObject())
            {
                if (validPlaylists is not null && !validPlaylists.Contains(entry.Name))
                    continue;
                if (entry.Value.ValueKind != JsonValueKind.Object || !entry.Value.TryGetProperty("Result", out var res))
                    continue;
                anyProbe = true;
                var status = res.TryGetProperty("Status", out var s) ? s.GetString() : null;
                if (status == "confirmed")
                {
                    int? profile = res.TryGetProperty("Profile", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : null;
                    string? layer = res.TryGetProperty("EnhancementLayer", out var l) ? l.GetString() : null;
                    bestDv = profile is int pf
                        ? (string.IsNullOrEmpty(layer) ? $"DV P{pf}" : $"DV P{pf} {layer}")
                        : "DV";
                }
                else if (status == "no-enhancement-layer") anyNoEl = true;
                else if (status == "failed") anyFailed = true;
                else if (status == "unknown") anyUnknown = true;
            }
            if (bestDv is not null) return new("dv", bestDv);
            if (anyNoEl) return new("no-dv", null);
            if (anyFailed) return new("failed", null);
            if (anyUnknown) return new("unknown", null);
            return new(anyProbe ? "unknown" : "pending", null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new("failed", null);
        }
    }

    private string StateFolder => Path.Combine(paths.DataPath, ScanTask.StateDirectory);
    private string DiscStateFolder => Path.Combine(paths.DataPath, DiscEditionStore.StateDirectory);
}
