using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MaftySubtitleTitles;

public sealed class ScanTask(ILibraryManager library, IMediaEncoder encoder, IMediaStreamRepository repository,
    IApplicationPaths paths, ILogger<ScanTask> log) : IScheduledTask
{
    public string Name => "Identify subtitle track titles";
    public string Key => TaskKey;
    public string Description => "Inspect subtitle content and cache detected languages and ASS effects for mReel without modifying Jellyfin metadata.";
    public string Category => "Library";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];

    internal const string StateDirectory = "mafty-subtitle-titles";
    internal const string TaskKey = "MaftySubtitleTitles";
    private const int BitmapEvidenceVersion = 2;
    private const int PreviousBitmapRecognitionVersion = 7;
    private const int BitmapRecognitionVersion = 8;
    private const int AssEffectsVersion = 2;

    internal sealed record ScanRecord(string Fingerprint, TrackEdit[] Tracks, TrackIssue[]? Issues = null,
        string? SourceIssue = null, JsonElement? TitleHistory = null, string? DiscPlaylist = null, string? MediaStamp = null);
    internal sealed record TrackIssue(int Index, string? Codec, string Reason);
    internal sealed record TrackEdit(int Index, string Codec, string? Proposed, Language Language, AssEffects? Effect,
        bool Reused = false, string? Languages = null, bool BitmapInconclusive = false, int BitmapVersion = 0,
        int EffectsVersion = 0, int? Pid = null);
    private sealed record Input(MediaStream Stream, string Path, string Format);

    private static bool IsBitmap(Input input) => IsBitmap(input.Format);
    private static bool IsBitmap(string format) => format is "sup" or "dvd" or "dvb" or "xsub";

    private static bool CurrentBitmapResult(TrackEdit edit, bool refreshMkvInconclusive) => edit.BitmapVersion == BitmapRecognitionVersion
        || edit.BitmapVersion == PreviousBitmapRecognitionVersion
        || (edit.BitmapVersion == BitmapEvidenceVersion && !(refreshMkvInconclusive && edit.BitmapInconclusive))
        || (edit is { Reused: false, BitmapInconclusive: false } && edit.Languages?.Contains(',') == true);

    internal static bool ShouldReviewBitmapScript(Language detected, string? languages)
    {
        if (detected != Language.Chinese) return false;
        var codes = languages.AsSpan();
        foreach (var range in codes.Split(','))
            if (codes[range].SequenceEqual("zh")) return true;
        return false;
    }

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("Plugin not initialized");
        var config = plugin.Configuration;
        var tools = plugin.Tools;
        if (!tools.Available)
            throw new InvalidOperationException("The bundled subtitle tools are missing or incompatible. Install the Linux x86-64 or ARM64 package.");
        var state = Path.Combine(paths.DataPath, StateDirectory);
        Directory.CreateDirectory(state);
        var libraryIds = library.GetVirtualFolders().Select(folder => Guid.TryParse(folder.ItemId, out var id) ? id : Guid.Empty).ToHashSet();
        var selected = config.LibraryIds.Distinct().ToArray();
        if (selected.Length == 0 || selected.Any(id => id == Guid.Empty || !libraryIds.Contains(id)))
        {
            log.LogWarning("Configure LibraryIds with explicit Jellyfin library folder IDs before running {Key}", Key);
            return;
        }
        InternalItemsQuery ScanQuery(BaseItemKind[] itemTypes) => new()
        {
            AncestorIds = selected, Recursive = true, IsVirtualItem = false, IncludeItemTypes = itemTypes, Limit = 200
        };
        using var fullRun = ScanCoordinator.EnterFullSubtitleScan();
        var query = ScanQuery([BaseItemKind.Movie, BaseItemKind.Episode]);
        int count = library.GetCount(query), done = 0;
        var visited = new HashSet<Guid>();
        var reuse = config.ReuseSeasonSubtitles ? new SeasonReuse() : null;
        var runScope = ScanProgressHub.BeginFullRun("subtitle", count);
        string finishStatus = "Completed";
        try
        {
            if (reuse is not null)
                await LoadSeasonEvidence(ScanQuery([BaseItemKind.Episode]), state, config.EnableBitmapOcr, reuse, cancellationToken).ConfigureAwait(false);
            while (true)
            {
                var page = library.GetItemList(query);
                if (page.Count == 0) break;
                foreach (var item in page)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var sources = item.GetMediaSources(false);
                    bool emittedItem = false;
                    foreach (var source in sources)
                    {
                        if (!Guid.TryParse(source.Id, out var id) || !visited.Add(id)) continue;
                        emittedItem |= await ScanMediaSourceAsync(item, source, sources.Count, state, config, tools, reuse, done, count, cancellationToken).ConfigureAwait(false);
                    }
                    done++;
                    if (!emittedItem) ScanProgressHub.ProgressTick("subtitle", done, count);
                    progress.Report(Math.Min(99, 100.0 * done / Math.Max(1, count)));
                }
                query.StartIndex = done;
            }
            progress.Report(100);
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
            ScanProgressHub.EndRun(runScope, "subtitle", finishStatus, done, count);
        }
    }

    /// <summary>
    /// 供单片源手动触发和入库增量扫描复用的纯只读单片源扫描入口。
    /// </summary>
    internal async Task<bool> ScanSingleSourceAsync(BaseItem item, Guid sourceId, PluginConfiguration config, CancellationToken ct)
    {
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("Plugin not initialized");
        var tools = plugin.Tools;
        if (!tools.Available)
            return false;
        var sources = item.GetMediaSources(false);
        var source = sources.FirstOrDefault(entry => Guid.TryParse(entry.Id, out var id) && id == sourceId);
        if (source is null) return false;
        var state = Path.Combine(paths.DataPath, StateDirectory);
        Directory.CreateDirectory(state);
        var runScope = ScanProgressHub.BeginStandaloneRun("subtitle", 1);
        string status = "Completed";
        try
        {
            await ScanMediaSourceAsync(item, source, sources.Count, state, config, tools, reuse: null, doneItems: 0, totalItems: 1, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            status = "Cancelled";
            throw;
        }
        catch
        {
            status = "Failed";
            throw;
        }
        finally
        {
            ScanProgressHub.EndRun(runScope, "subtitle", status, 1, 1);
        }
    }

    private async Task<bool> ScanMediaSourceAsync(BaseItem item, MediaBrowser.Model.Dto.MediaSourceInfo source, int sourceCount,
        string state, PluginConfiguration config, BundledTools tools, SeasonReuse? reuse, int doneItems, int totalItems, CancellationToken ct)
    {
        if (!Guid.TryParse(source.Id, out var id) || source.Path is not { } path || !Path.IsPathFullyQualified(path))
            return false;
        var episode = item as Episode;
        var number = episode is null ? null : EpisodeNumber.Resolve(episode, path);
        var title = episode is { ParentIndexNumber: int s } && number is int e
            ? $"{episode.SeriesName} S{s:D2}E{e:D2} – {episode.Name}" : item.Name;
        var skipReuse = episode is null ? null : ReuseExclusion(episode, sourceCount, path, number);
        var season = skipReuse is null && episode is not null ? episode.SeasonId : Guid.Empty;
        var poster = episode?.Series ?? (item is Video { PrimaryVersionId: { } primaryId }
            ? library.GetItemById(primaryId) ?? item : item);
        Guid posterId = poster.Id;
        Guid? imageId = poster.HasImage(ImageType.Primary) ? poster.Id : null;
        bool emitted = false;

        var discStore = new DiscEditionStore(paths.DataPath);
        await ScanCoordinator.WithSubtitleLockAsync(id, async () =>
        {
            bool isDisc = DiscVolume.IsDisc(path);
            if (isDisc)
            {
                await ProbeDiscForSourceAsync(discStore, posterId, id, imageId, item.Name, path, doneItems, totalItems, ct).ConfigureAwait(false);
            }
            if (!File.Exists(path) && !isDisc)
            {
                if (Streams(id).Any(stream => stream.Type == MediaStreamType.Subtitle))
                    await RecordSourceIssue("fileUnavailable").ConfigureAwait(false);
                return;
            }
            var ticks = source.RunTimeTicks ?? (isDisc ? 0 : item.RunTimeTicks ?? 0);
            try
            {
                emitted = await Scan(id, posterId, imageId, title, path, TimeSpan.FromTicks(ticks).TotalSeconds,
                    state, config, tools, season, number.GetValueOrDefault(), reuse, skipReuse, doneItems, totalItems, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Subtitle scan failed: {Title} [{File}, source {SourceId}]", title, Path.GetFileName(path), id);
                await RecordSourceIssue("scanFailed").ConfigureAwait(false);
                ScanProgressHub.ItemDone("subtitle", posterId, id, imageId, title, Path.GetFileName(path),
                    doneItems + 1, totalItems, issueCount: 1, subtitleState: "issue", detail: ex.Message);
                emitted = true;
            }
        }, ct).ConfigureAwait(false);
        return emitted;

        async Task ProbeDiscForSourceAsync(DiscEditionStore store, Guid discPosterId, Guid discSourceId, Guid? discImageId,
            string discTitle, string discPath, int discDone, int discTotal, CancellationToken discCt)
        {
            var fileName = Path.GetFileName(discPath);
            string? bestDv = null;
            string discState = "no-dv";
            int probed = 0;
            try
            {
                await ScanCoordinator.WithDiscLockAsync(discSourceId, () =>
                    store.Scan(encoder.ProbePath, discPath, discSourceId, (playlist, status, profile, layer) =>
                    {
                        probed++;
                        if (probed == 1)
                            ScanProgressHub.ItemStarted("disc", discPosterId, discSourceId, discImageId, discTitle, fileName, 0, discDone, discTotal, "discProbe");
                        log.LogInformation("Blu-ray result: {Title} [{File}, source {SourceId}, {Playlist}] – {Status}, Dolby Vision profile {Profile} ({Layer})",
                            discTitle, fileName, discSourceId, playlist, status, profile, layer ?? "—");
                        if (status == "confirmed")
                        {
                            discState = "dv";
                            bestDv = profile is int pf ? (string.IsNullOrEmpty(layer) ? $"DV P{pf}" : $"DV P{pf} {layer}") : "DV";
                        }
                        else if (status == "failed" && discState != "dv") discState = "failed";
                        else if (status == "unknown" && discState == "no-dv") discState = "unknown";
                        ScanProgressHub.TrackDone("disc", discPosterId, discSourceId, discTitle, fileName, null, probed, probed, "BD",
                            bestDv ?? (status == "no-enhancement-layer" ? "无杜比视界增强层" : status), null, status, detail: playlist);
                    }, discCt), discCt).ConfigureAwait(false);
                if (probed > 0)
                {
                    ScanProgressHub.ItemDone("disc", discPosterId, discSourceId, discImageId, discTitle, fileName,
                        discDone + 1, discTotal, discState: discState, dolbyVisionLabel: bestDv);
                    emitted = true;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Blu-ray probe failed: {Title} [{File}, source {SourceId}]", discTitle, fileName, discSourceId);
                ScanProgressHub.ItemDone("disc", discPosterId, discSourceId, discImageId, discTitle, fileName,
                    discDone + 1, discTotal, discState: "failed", detail: ex.Message);
                emitted = true;
            }
        }

        async Task RecordSourceIssue(string issue)
        {
            var file = Path.Combine(state, id.ToString("N") + ".json");
            try
            {
                var old = await ReadRecord(file, ct).ConfigureAwait(false);
                await SaveRecord(file, (old ?? new("", [])) with { SourceIssue = issue }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            { log.LogWarning(ex, "Could not store subtitle scan status: {Title} [{File}]", title, Path.GetFileName(path)); }
        }
    }

    private IReadOnlyList<MediaStream> Streams(Guid id) => repository.GetMediaStreams(new MediaStreamQuery { ItemId = id });

    private static string? ReuseExclusion(Episode episode, int sourceCount, string path, int? number) => episode switch
    {
        _ when DiscVolume.IsDisc(path) => "Blu-ray disc",
        _ when sourceCount != 1 => "multiple media sources",
        { ParentIndexNumber: not > 0 } => "not a regular season",
        { IndexNumberEnd: not null } => "multi-episode file",
        _ when number is not > 0 => "missing valid episode number",
        { SeasonId: var seasonId } when seasonId == Guid.Empty => "missing season ID",
        _ => null,
    };

    private async Task LoadSeasonEvidence(InternalItemsQuery query, string state, bool bitmapEnabled, SeasonReuse reuse, CancellationToken ct)
    {
        var visited = new HashSet<Guid>();
        int offset = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var page = library.GetItemList(query);
            if (page.Count == 0) return;
            foreach (var item in page)
            {
                ct.ThrowIfCancellationRequested();
                if (item is not Episode episode) continue;
                var sources = episode.GetMediaSources(false);
                foreach (var source in sources)
                {
                    if (!Guid.TryParse(source.Id, out var id) || source.Path is not { } path
                        || !Path.IsPathFullyQualified(path) || !visited.Add(id)) continue;
                    var number = EpisodeNumber.Resolve(episode, path);
                    if (ReuseExclusion(episode, sources.Count, path, number) is not null) continue;
                    try
                    {
                        var record = await ReadRecord(Path.Combine(state, id.ToString("N") + ".json"), ct).ConfigureAwait(false);
                        if (record is not { SourceIssue: null }
                            || !Array.Exists(record.Tracks, static edit => edit is { Reused: false, Effect: not null, Languages: not null })
                            || !File.Exists(path)
                            || !string.Equals(library.GetItemById(id)?.Path, path, StringComparison.Ordinal)) continue;
                        var rows = Streams(id);
                        var inputs = Inputs(rows, path, disc: false);
                        if (inputs.Length == 0 || !CacheMatches(record, Fingerprint(path, inputs), inputs, path, disc: false)) continue;
                        bool mkv = Path.GetExtension(path).Equals(".mkv", StringComparison.OrdinalIgnoreCase);
                        SeasonReuse.Episode? sample = null;
                        foreach (var input in inputs)
                        {
                            var stream = input.Stream;
                            if (stream.IsExternal || (IsBitmap(input) && !bitmapEnabled)
                                || record.Issues?.Any(issue => issue.Index == stream.Index && issue.Codec == stream.Codec) == true) continue;
                            var saved = Find(record.Tracks, stream);
                            if (RefreshReason(input, saved, mkv) is not null
                                || DirectCachedEdit(saved) is not { } direct) continue;
                            sample ??= reuse.Begin(episode.SeasonId, number.GetValueOrDefault(), path, rows);
                            sample.Observe(direct);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        log.LogDebug(ex, "Could not preload subtitle season evidence for {SourceId}", id);
                    }
                }
            }
            offset += page.Count;
            query.StartIndex = offset;
        }
    }

    private async Task<bool> Scan(Guid id, Guid posterId, Guid? imageId, string title, string path, double duration, string state,
        PluginConfiguration config, BundledTools tools, Guid season, int episodeNumber, SeasonReuse? reuse, string? skipReuse,
        int doneItems, int totalItems, CancellationToken ct)
    {
        var recordPath = Path.Combine(state, id.ToString("N") + ".json");
        var record = await ReadRecord(recordPath, ct).ConfigureAwait(false);
        var rows = Streams(id);
        var subtitles = rows.Where(row => row.Type == MediaStreamType.Subtitle).ToArray();
        if (subtitles.Length == 0) return false;
        if (!string.Equals(library.GetItemById(id)?.Path, path, StringComparison.Ordinal)) return false;
        var fileName = Path.GetFileName(path);
        var isDisc = DiscVolume.IsDisc(path);
        var inputs = Inputs(subtitles, path, isDisc);
        if (isDisc && !config.EnableBitmapOcr)
        {
            await SaveRecord(recordPath, (record ?? new("", [])) with { SourceIssue = "bitmapDisabled" }, ct).ConfigureAwait(false);
            return false;
        }
        bool itemAnnounced = false;
        void EnsureItemStarted(string phase)
        {
            if (itemAnnounced) return;
            itemAnnounced = true;
            ScanProgressHub.ItemStarted("subtitle", posterId, id, imageId, title, fileName, subtitles.Length, doneItems, totalItems, phase);
        }
        DiscSubtitleProbe? disc = null;
        if (isDisc)
        {
            if (inputs.Length == 0)
            {
                await SaveRecord(recordPath, (record ?? new("", [])) with { SourceIssue = "fileUnavailable" }, ct).ConfigureAwait(false);
                return false;
            }
            var stamp = DiscVolume.Stamp.Read(path)
                ?? throw new InvalidDataException("Blu-ray disc is unavailable");
            EnsureItemStarted("discProbe");
            disc = await DiscSubtitleProbe.Read(encoder.ProbePath, path, rows, ct).ConfigureAwait(false);
            if (DiscVolume.Stamp.Read(path) != stamp)
                throw new InvalidDataException("Blu-ray disc changed during probe");
        }
        var fingerprint = Fingerprint(path, inputs, disc);
        bool cacheMatches = CanReuseCachedRecord(record, fingerprint, inputs, path, isDisc);
        var cached = cacheMatches ? record!.Tracks : [];
        var tracks = inputs.Where(input => !IsBitmap(input)
            || (config.EnableBitmapOcr && (disc is null || disc.IsSubtitleInPlaylist(input.Stream.Index)))).ToArray();
        var issues = new List<TrackIssue>();
        foreach (var stream in subtitles)
        {
            var format = SubtitleFormat(stream.Codec);
            if (format is null || (isDisc && (stream.IsExternal || format != "sup"))) AddIssue(stream, "unsupported");
            else if (!inputs.Any(input => ReferenceEquals(input.Stream, stream))) AddIssue(stream, "fileUnavailable");
            else if (!config.EnableBitmapOcr && IsBitmap(format)) AddIssue(stream, "bitmapDisabled");
            else if (disc is not null && !disc.IsSubtitleInPlaylist(stream.Index)) AddIssue(stream, "discPlaylistUnused");
        }
        var episode = season != Guid.Empty ? reuse?.Begin(season, episodeNumber, path, rows) : null;
        bool mkv = Path.GetExtension(path).Equals(".mkv", StringComparison.OrdinalIgnoreCase);
        var edits = new List<TrackEdit>(tracks.Length);
        var selected = new List<Input>();
        Dictionary<string, int>? reasons = episode is null ? null : [];
        int reused = 0, cachedCount = 0;
        bool dirty = record is null || !cacheMatches || record.SourceIssue is not null;
        foreach (var input in tracks)
        {
            var stream = input.Stream;
            var saved = Find(cached, stream);
            bool bitmap = IsBitmap(input);
            var refresh = RefreshReason(input, saved, mkv);
            if (refresh is null && DirectCachedEdit(saved) is { } direct)
            {
                if (disc is not null && direct.Pid != disc.Pid(stream.Index))
                    direct = direct with { Pid = disc.Pid(stream.Index) };
                dirty |= direct != saved;
                edits.Add(direct);
                cachedCount++;
                continue;
            }
            var decision = saved is { Reused: false, Languages: null }
                ? new SeasonReuse.Decision(null, "language list missing")
                : episode?.Suggest(stream, refresh is not null ? null : saved)
                    ?? (refresh is not null ? new SeasonReuse.Decision(null, refresh) : default);
            if (decision.Edit is { } inference)
            {
                if (bitmap) inference = inference with { BitmapVersion = BitmapRecognitionVersion };
                else if (input.Format == "ass") inference = inference with { EffectsVersion = AssEffectsVersion };
                edits.Add(inference);
                dirty |= inference != saved;
                reused++;
                continue;
            }
            if (reasons is not null && decision.Reason is { } reason)
                reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
            selected.Add(input);
        }

        int firstInspectedEdit = edits.Count;
        int trackProgress = 0;
        if (selected.Count > 0)
        {
            dirty = true;
            EnsureItemStarted(selected.Any(IsBitmap) ? "bitmapOcr" : "textSample");
            var work = Directory.CreateTempSubdirectory("mafty-subtitles-").FullName;
            try
            {
                foreach (var input in selected.Where(IsBitmap))
                {
                    trackProgress++;
                    if (disc is null && duration <= 0)
                    {
                        log.LogInformation("Bitmap subtitle skipped: {Title} track {Track} – missing playback duration", title, input.Stream.Index);
                        AddIssue(input.Stream, "missingDuration");
                        ScanProgressHub.TrackDone("subtitle", posterId, id, title, fileName, input.Stream.Index,
                            trackProgress, selected.Count, input.Stream.Codec, null, null, "skipped", detail: "missingDuration");
                        continue;
                    }
                    ScanProgressHub.TrackStarted("subtitle", posterId, id, title, fileName, input.Stream.Index,
                        trackProgress, selected.Count, input.Stream.Codec, "bitmapOcr", input.Stream.Title);
                    try
                    {
                        var sampled = disc is null
                            ? await tools.ReadBitmap(input.Path, input.Stream.IsExternal ? -1 : input.Stream.Index, duration, ct).ConfigureAwait(false)
                            : await tools.ReadDiscBitmap(DiscVolume.FolderRoot(path) ?? path, disc.Playlist, disc.Pid(input.Stream.Index), duration, ct).ConfigureAwait(false);
                        var (detected, languages) = await Recognition.DetectBitmap(sampled.Images, tools, work, ct).ConfigureAwait(false);
                        // 全部轨道均完成 OCR 与片头特效实测；仅在模型无法辨认文字（如泰/俄/希/韩等非中英日文字）时，
                        // 用蓝光原盘 .mpls STN_table 官方语种兜底，既不跳过任何轨道，也避免满屏证据不足。
                        if (languages.Length == 0 && disc is not null
                            && Recognition.NormalizeKnownNonCjkLanguage(disc.PlaylistLanguage(input.Stream.Index) ?? input.Stream.Language) is { } discFallback)
                        {
                            languages = discFallback;
                        }
                        var fxLabel = sampled.Effects == AssEffects.Full ? "Full" : null;
                        if (languages.Length == 0)
                        {
                            edits.Add(new TrackEdit(input.Stream.Index, input.Stream.Codec, null,
                                Language.Unknown, sampled.Effects, Languages: "", BitmapInconclusive: true,
                                BitmapVersion: BitmapRecognitionVersion, Pid: disc?.Pid(input.Stream.Index)));
                            log.LogInformation("Bitmap subtitle inconclusive: {Title} track {Track} – sampled evidence insufficient", title, input.Stream.Index);
                            ScanProgressHub.TrackDone("subtitle", posterId, id, title, fileName, input.Stream.Index,
                                trackProgress, selected.Count, input.Stream.Codec, null, fxLabel, "insufficient");
                        }
                        else
                        {
                            var proposed = TitleRules.FormatTitle(detected, languages);
                            AddEdit(input.Stream, detected, sampled.Effects, languages, BitmapRecognitionVersion);
                            ScanProgressHub.TrackDone("subtitle", posterId, id, title, fileName, input.Stream.Index,
                                trackProgress, selected.Count, input.Stream.Codec, proposed, fxLabel, "detected");
                        }
                    }
                    catch (Exception ex) when (IsScanError(ex))
                    {
                        AddIssue(input.Stream, "scanFailed");
                        log.LogInformation("Bitmap subtitle failed: {Title} track {Track} – {Reason}", title, input.Stream.Index, ex.Message);
                        ScanProgressHub.TrackDone("subtitle", posterId, id, title, fileName, input.Stream.Index,
                            trackProgress, selected.Count, input.Stream.Codec, null, null, "failed", detail: "scanFailed");
                    }
                }

                foreach (var group in selected.Where(input => !IsBitmap(input)).GroupBy(input => input.Path, StringComparer.Ordinal))
                {
                    var groupInputs = group.ToArray();
                    bool isEmbeddedGroup = !groupInputs[0].Stream.IsExternal;
                    long fileBytes = isEmbeddedGroup ? new FileInfo(group.Key).Length : 0;
                    var primaryWindows = isEmbeddedGroup ? Recognition.TextSampleWindows(duration, fileBytes) : [];
                    ScanProgressHub.TrackStarted("subtitle", posterId, id, title, fileName, groupInputs[0].Stream.Index,
                        trackProgress + 1, selected.Count, groupInputs[0].Stream.Codec,
                        primaryWindows.Length > 0 ? "textSample" : "textExtract",
                        groupInputs.Length > 1 ? $"{groupInputs.Length} 轨批量提取" : groupInputs[0].Stream.Title);

                    var pendingFullExtract = new List<Input>();
                    if (primaryWindows.Length > 0)
                    {
                        // 首轮 5 窗口轻抽样：若某窗失败或全员 0 对白（踩到片头/片尾/静音段），就地向片内偏移 ±5% 重试一次。
                        var rawSamples = new Dictionary<int, List<string>>();
                        int primaryOk = 0;
                        for (int w = 0; w < primaryWindows.Length; w++)
                        {
                            var (ok, cuesAdded) = await ExtractSingleSampleWindowAsync(
                                group.Key, groupInputs, primaryWindows[w], work, $"p{w}", rawSamples, ct).ConfigureAwait(false);
                            if (!ok || cuesAdded == 0)
                            {
                                if (Recognition.ShiftedRetryWindow(duration, primaryWindows[w].StartSeconds) is { } shifted)
                                {
                                    var (retryOk, _) = await ExtractSingleSampleWindowAsync(
                                        group.Key, groupInputs, shifted, work, $"r{w}", rawSamples, ct).ConfigureAwait(false);
                                    ok |= retryOk;
                                }
                            }
                            if (ok) primaryOk++;
                        }

                        if (primaryOk < 3)
                        {
                            pendingFullExtract.AddRange(groupInputs);
                        }
                        else
                        {
                            var unresolved = new List<Input>();
                            var latestDecisions = new Dictionary<int, (Language Detected, string Languages, AssEffects Effects, int CueCount)>();
                            foreach (var input in groupInputs)
                            {
                                var (cues, effects) = ParseSampledText(input.Format, rawSamples.GetValueOrDefault(input.Stream.Index));
                                try
                                {
                                    var (detected, languages) = await Recognition.DetectText(cues, tools, work, ct).ConfigureAwait(false);
                                    latestDecisions[input.Stream.Index] = (detected, languages, effects, cues.Count);
                                    if (Recognition.IsTextEvidenceSettled(detected, languages) || input.Stream.IsForced)
                                        AddEdit(input.Stream, detected, effects, languages);
                                    else
                                        unresolved.Add(input);
                                }
                                catch (Exception ex) when (IsScanError(ex))
                                {
                                    AddIssue(input.Stream, "scanFailed");
                                    log.LogWarning(ex, "Subtitle recognition failed: {Title} track {Track}", title, input.Stream.Index);
                                }
                            }

                            // 仅对未定论的非强制轨道渐进补抽偏移窗口，每补 1 窗立即重判，达标即早停不再读盘。
                            if (unresolved.Count > 0)
                            {
                                var offsetWindows = Recognition.ProgressiveTextSampleWindows(duration, fileBytes);
                                for (int w = 0; w < offsetWindows.Length && unresolved.Count > 0; w++)
                                {
                                    await ExtractSingleSampleWindowAsync(
                                        group.Key, unresolved.ToArray(), offsetWindows[w], work, $"e{w}", rawSamples, ct).ConfigureAwait(false);

                                    var stillUnresolved = new List<Input>();
                                    foreach (var input in unresolved)
                                    {
                                        var (cues, effects) = ParseSampledText(input.Format, rawSamples.GetValueOrDefault(input.Stream.Index));
                                        try
                                        {
                                            var (detected, languages) = await Recognition.DetectText(cues, tools, work, ct).ConfigureAwait(false);
                                            latestDecisions[input.Stream.Index] = (detected, languages, effects, cues.Count);
                                            if (Recognition.IsTextEvidenceSettled(detected, languages))
                                                AddEdit(input.Stream, detected, effects, languages);
                                            else
                                                stillUnresolved.Add(input);
                                        }
                                        catch (Exception ex) when (IsScanError(ex))
                                        {
                                            AddIssue(input.Stream, "scanFailed");
                                            log.LogWarning(ex, "Subtitle recognition failed: {Title} track {Track}", title, input.Stream.Index);
                                        }
                                    }
                                    unresolved = stillUnresolved;
                                }

                                // 仍未定论时：仅当所有偏移窗口累加后依然 0 对白（典型 seek 失效容器）才回退全量；否则采用现有结论不白扫全盘。
                                if (unresolved.Count > 0)
                                {
                                    int totalCues = unresolved.Sum(input => latestDecisions.GetValueOrDefault(input.Stream.Index).CueCount);
                                    if (totalCues == 0)
                                    {
                                        log.LogDebug("Progressive text sampling yielded 0 cues for {Title} [{File}]; falling back to full extract for {Count} track(s)",
                                            title, Path.GetFileName(group.Key), unresolved.Count);
                                        pendingFullExtract.AddRange(unresolved);
                                    }
                                    else
                                    {
                                        foreach (var input in unresolved)
                                        {
                                            if (latestDecisions.TryGetValue(input.Stream.Index, out var final))
                                                AddEdit(input.Stream, final.Detected, final.Effects, final.Languages);
                                        }
                                    }
                                }
                            }
                        }
                    }
                    else
                    {
                        pendingFullExtract.AddRange(groupInputs);
                    }

                    if (pendingFullExtract.Count > 0)
                    {
                        var args = new List<string> { "-nostdin", "-v", "error", "-i", group.Key };
                        foreach (var input in pendingFullExtract)
                        {
                            args.AddRange(["-map", input.Stream.IsExternal ? "0:s:0" : $"0:{input.Stream.Index}",
                                "-c:s", input.Format == "ass" ? "copy" : "srt", "-f", input.Format, Output(work, input)]);
                        }
                        try { await Tool.Run(encoder.EncoderPath, args, ct, TimeSpan.FromHours(2)).ConfigureAwait(false); }
                        catch (Exception ex) when (IsScanError(ex))
                        {
                            foreach (var input in pendingFullExtract) AddIssue(input.Stream, "scanFailed");
                            log.LogWarning(ex, "Subtitle extraction failed: {Title} [{File}]", title, Path.GetFileName(group.Key));
                            continue;
                        }
                        foreach (var input in pendingFullExtract)
                        {
                            var stream = input.Stream;
                            try
                            {
                                var extracted = Output(work, input);
                                var (cues, effects) = input.Format switch
                                {
                                    "ass" => Recognition.Ass(await File.ReadAllLinesAsync(extracted, ct).ConfigureAwait(false)),
                                    _ => (Recognition.Srt(await File.ReadAllTextAsync(extracted, ct).ConfigureAwait(false)).ToList(), AssEffects.None),
                                };
                                var (detected, languages) = await Recognition.DetectText(cues, tools, work, ct).ConfigureAwait(false);
                                AddEdit(stream, detected, effects, languages);
                            }
                            catch (Exception ex) when (IsScanError(ex))
                            {
                                AddIssue(stream, "scanFailed");
                                log.LogWarning(ex, "Subtitle recognition failed: {Title} track {Track}", title, stream.Index);
                            }
                        }
                    }
                }
            }
            finally { Directory.Delete(work, recursive: true); }
        }

        var current = Streams(id);
        if (!SourceMatches(id, current, path, disc, fingerprint))
        {
            await SaveRecord(recordPath, (record ?? new("", [])) with { SourceIssue = "sourceChanged" }, ct).ConfigureAwait(false);
            if (itemAnnounced)
                ScanProgressHub.ItemDone("subtitle", posterId, id, imageId, title, fileName, doneItems + 1, totalItems,
                    issueCount: 1, subtitleState: "issue", detail: "sourceChanged");
            return itemAnnounced;
        }
        var discPlaylistName = disc is not null ? $"{disc.Playlist:D5}.mpls" : record?.DiscPlaylist;
        var currentMediaStamp = FormatMediaStamp(path);
        var history = edits.Concat(cached.Where(edit => !edits.Any(active => active.Index == edit.Index && active.Codec == edit.Codec)
            && !issues.Any(issue => issue.Index == edit.Index && issue.Codec == edit.Codec && issue.Reason != "bitmapDisabled")))
            .OrderBy(edit => edit.Index).ToArray();
        bool issuesChanged = !issues.SequenceEqual(record?.Issues ?? []);
        bool metaChanged = discPlaylistName != record?.DiscPlaylist || currentMediaStamp != record?.MediaStamp;
        if (dirty || issuesChanged || metaChanged)
            await SaveRecord(recordPath, new(fingerprint, history, issues.ToArray(), null, record?.TitleHistory, discPlaylistName, currentMediaStamp), ct).ConfigureAwait(false);
        if (episode is not null)
            for (int i = firstInspectedEdit; i < edits.Count; i++)
                if (StreamsMatch(edits[i], rows)) episode.Observe(edits[i]);

        if (dirty || itemAnnounced)
        {
            int detectedCount = history.Count(edit => !edit.BitmapInconclusive && TitleRules.FormatTitle(edit.Language, edit.Languages) is not null);
            var explanation = reasons?.Count > 0
                ? string.Join(", ", reasons.Select(reason => $"{reason.Value} {reason.Key}"))
                : selected.Count > 0 && reuse is not null && skipReuse is not null ? skipReuse : "—";
            int limited = history.Count(edit => edit.Effect == AssEffects.Limited);
            int full = history.Count(edit => edit.Effect == AssEffects.Full);
            int failedIssues = issues.Count(issue => issue.Reason is not ("bitmapDisabled" or "bitmapLanguageSkipped" or "discPlaylistUnused" or "missingDuration" or "unsupported"));
            int inconclusiveCount = history.Count(edit => edit.BitmapInconclusive || (TitleRules.FormatTitle(edit.Language, edit.Languages) is null && edit.Effect != AssEffects.Full));
            int issueCount = failedIssues + (detectedCount == 0 && full == 0 && inconclusiveCount > 0 ? inconclusiveCount : 0);
            string subState = issueCount > 0 ? "issue" : "ok";
            if (dirty)
            {
                log.LogInformation("Subtitles (read-only): {Title} [{File}] – scanned {Scanned}, season reused {Reused}, cached {Cached}; identified {Detected}; limited ASS effects {Limited}, full effects {Full}. Scan reasons: {Reasons}",
                    title, fileName, selected.Count, reused, cachedCount, detectedCount, limited, full, explanation);
            }
            string summaryDetail = selected.Count > 0
                ? $"已扫 {selected.Count} 轨，识别 {detectedCount} 轨" + (full > 0 ? $" · FX {full}" : "")
                : reused > 0
                    ? $"同季复用 {reused} 轨" + (full > 0 ? $" · FX {full}" : "")
                    : $"已识别 {detectedCount} 轨";
            ScanProgressHub.ItemDone("subtitle", posterId, id, imageId, title, fileName,
                doneItems + 1, totalItems, detectedCount: detectedCount, effectsCount: full, issueCount: issueCount,
                subtitleState: subState, detail: summaryDetail, recordInFeed: selected.Count > 0 || reused > 0 || issueCount > 0);
            return true;
        }
        return false;

        void AddEdit(MediaStream stream, Language detected, AssEffects effects, string languages, int bitmapVersion = 0)
        {
            var proposed = TitleRules.FormatTitle(detected, languages);
            int effectsVersion = SubtitleFormat(stream.Codec) == "ass" ? AssEffectsVersion : 0;
            edits.Add(new TrackEdit(stream.Index, stream.Codec, proposed, detected, effects,
                Languages: languages, BitmapVersion: bitmapVersion, EffectsVersion: effectsVersion,
                Pid: disc?.Pid(stream.Index)));
            if (bitmapVersion == 0 && selected.Count > 0)
            {
                trackProgress++;
                ScanProgressHub.TrackDone("subtitle", posterId, id, title, fileName, stream.Index,
                    Math.Min(trackProgress, selected.Count), selected.Count, stream.Codec,
                    proposed, effects == AssEffects.Full ? "Full" : null,
                    proposed is not null ? "detected" : "insufficient");
            }
            log.LogDebug("Subtitle track {Index}: {Title} [{File}, source {SourceId}] – {Original} → {Detected}",
                stream.Index, title, Path.GetFileName(path), id, stream.Title, proposed ?? "(none)");
        }

        void AddIssue(MediaStream stream, string reason) => issues.Add(new(stream.Index, stream.Codec, reason));

        static bool StreamsMatch(TrackEdit edit, IReadOnlyList<MediaStream> streams)
            => streams.Any(stream => stream.Type == MediaStreamType.Subtitle && !stream.IsExternal
                && stream.Index == edit.Index && stream.Codec == edit.Codec);
    }

    internal static bool HasMatchingDiscMediaStamp(ScanRecord record, string? sourcePath)
        => Recognition.HasMatchingDiscMediaStamp(record.MediaStamp, sourcePath);

    internal static bool CanReuseDiscRecord(ScanRecord? record, string fingerprint, string? sourcePath)
        => record is not null && Recognition.CanReuseDiscSubtitleCache(record.Fingerprint, record.MediaStamp, fingerprint, sourcePath);

    private static bool CanReuseCachedRecord(ScanRecord? record, string fingerprint, Input[] inputs, string path, bool isDisc)
    {
        if (record is null) return false;
        if (isDisc) return CanReuseDiscRecord(record, fingerprint, path);
        return CacheMatches(record, fingerprint, inputs, path, disc: false);
    }

    private static bool CacheMatches(ScanRecord record, string fingerprint, Input[] inputs, string path, bool disc)
        => record.Fingerprint == fingerprint || (!disc &&
            record.Fingerprint == Fingerprint(path, inputs.Where(input => !IsBitmap(input) || input.Format == "sup").ToArray()));

    private static string? RefreshReason(Input input, TrackEdit? saved, bool mkv)
    {
        if (saved is null) return null;
        if (IsBitmap(input))
        {
            // 升级至 PGS 动画特效探测与 7 点采样后，旧版本未刷新过的位图轨自动重扫一次以补齐特效标记。
            if (saved.BitmapVersion < BitmapRecognitionVersion)
                return "PP-OCRv5 bitmap effects and 7-point upgrade";
            return CurrentBitmapResult(saved, mkv && !input.Stream.IsExternal) ? null : "bitmap evidence version changed";
        }
        // ASS 特效门槛升级后，仅对历史标为 Limited 且尚未按新版判定的 ASS 轨重新判定一次。
        if (input.Format == "ass" && saved.EffectsVersion < AssEffectsVersion && saved.Effect == AssEffects.Limited)
            return "ASS effects rule upgrade";
        return null;
    }

    private static TrackEdit? DirectCachedEdit(TrackEdit? saved)
    {
        if (saved is not { Reused: false, Effect: not null, Languages: { } languages }) return null;
        if (saved.BitmapInconclusive) return saved;
        var proposed = TitleRules.FormatTitle(saved.Language, languages);
        return proposed == saved.Proposed ? saved : saved with { Proposed = proposed };
    }

    private static TrackEdit? Find(TrackEdit[] cached, MediaStream stream)
        => Array.Find(cached, edit => edit.Index == stream.Index && edit.Codec == stream.Codec);

    private static async Task<ScanRecord?> ReadRecord(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return null;
        await using var file = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<ScanRecord>(file, cancellationToken: ct).ConfigureAwait(false);
    }

    private static bool IsScanError(Exception ex) => ex is IOException or InvalidDataException
        or TimeoutException or UnauthorizedAccessException or System.ComponentModel.Win32Exception;

    private static async Task SaveRecord(string path, ScanRecord record, CancellationToken ct)
    {
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true }), ct).ConfigureAwait(false);
        File.Move(temporary, path, overwrite: true);
    }

    private static Input[] Inputs(IReadOnlyList<MediaStream> streams, string path, bool disc) => streams
        .Where(stream => stream.Type == MediaStreamType.Subtitle && stream.Index >= 0 && (!disc || !stream.IsExternal))
        .Select(stream => (Stream: stream, Path: stream.IsExternal ? ExternalPath(stream) : path, Format: SubtitleFormat(stream.Codec)))
        .Where(row => row.Path is not null && (disc ? row.Format == "sup" : row.Format is not null)
            && (File.Exists(row.Path) || (disc && DiscVolume.FolderRoot(row.Path) is not null)))
        .Select(row => new Input(row.Stream, row.Path!, row.Format!)).OrderBy(row => row.Stream.Index).ToArray();

    internal static string? SubtitleFormat(string? codec) => codec?.ToLowerInvariant() switch
    {
        "ass" or "ssa" => "ass",
        "pgssub" or "hdmv_pgs_subtitle" or "pgs" => "sup",
        "dvdsub" or "dvd_subtitle" or "vobsub" => "dvd",
        "dvbsub" or "dvb_subtitle" => "dvb",
        "xsub" => "xsub",
        "subrip" or "srt" or "webvtt" or "mov_text" or "text" => "srt",
        _ => null,
    };

    private static string? ExternalPath(MediaStream stream)
        => stream.Path is { } path && stream.Codec?.ToLowerInvariant() is ("dvdsub" or "dvd_subtitle" or "vobsub")
            && Path.GetExtension(path).Equals(".sub", StringComparison.OrdinalIgnoreCase)
            ? Path.ChangeExtension(path, ".idx") : stream.Path;

    internal static bool IsDiscRecordFresh(
        ScanRecord record,
        string? sourcePath,
        IReadOnlyList<(int Index, string? Codec)> currentSubtitles)
    {
        var recordedTracks = record.Tracks.Select(t => (t.Index, (string?)t.Codec)).ToArray();
        var recordedIssues = record.Issues is { Length: > 0 }
            ? record.Issues.Select(i => (i.Index, i.Codec)).ToArray()
            : [];
        return Recognition.IsDiscSubtitleCacheValid(
            record.Fingerprint, record.MediaStamp, recordedTracks, recordedIssues, sourcePath, currentSubtitles);
    }

    /// <summary>
    /// 轻量核对缓存记录与当前磁盘文件是否一致（仅检查文件大小、修改时间与字幕流清单，零文件内容读取），
    /// 防止用户替换外挂字幕或视频文件后读取接口继续返回陈旧识别结果。
    /// </summary>
    internal static bool IsRecordFresh(ScanRecord record, string? sourcePath, IReadOnlyList<MediaStream> streams, bool isDisc)
    {
        if (string.IsNullOrEmpty(sourcePath) || string.IsNullOrEmpty(record.Fingerprint)) return false;
        if (!isDisc)
        {
            var inputs = Inputs(streams, sourcePath, disc: false);
            return CacheMatches(record, Fingerprint(sourcePath, inputs), inputs, sourcePath, disc: false);
        }
        var subtitles = streams.Where(s => s.Type == MediaStreamType.Subtitle)
            .Select(s => (s.Index, (string?)s.Codec)).ToArray();
        return IsDiscRecordFresh(record, sourcePath, subtitles);
    }

    internal static string? FormatMediaStamp(string path) => Recognition.FormatDiscMediaStamp(path);

    private bool SourceMatches(Guid id, IReadOnlyList<MediaStream> rows, string path, DiscSubtitleProbe? disc, string fingerprint)
        => (disc is null || (string.Equals(library.GetItemById(id)?.Path, path, StringComparison.Ordinal) && disc.MatchesRows(rows)))
            && Fingerprint(path, Inputs(rows, path, disc is not null), disc) == fingerprint;

    private static string Fingerprint(string movie, Input[] inputs, DiscSubtitleProbe? disc = null)
    {
        var text = new StringBuilder();
        foreach (var path in inputs.SelectMany(input => input.Stream.IsExternal && input.Format == "dvd"
                     ? new[] { input.Path, Path.ChangeExtension(input.Path, ".sub") } : [input.Path])
                 .Prepend(movie).Distinct(StringComparer.Ordinal))
        {
            var stamp = DiscVolume.Stamp.Read(path);
            if (stamp is null) { text.AppendLine(path); continue; }
            text.AppendLine($"{path}\t{stamp.Size}\t{stamp.Modified}");
        }
        foreach (var input in inputs) text.AppendLine($"{input.Stream.Index}\t{input.Stream.Codec}\t{input.Path}");
        if (disc is not null)
        {
            if (DiscVolume.FolderRoot(movie) is not null && DiscEditionStore.NavigationFingerprint(movie) is { } bdmvNav)
                text.AppendLine($"BDMV\t{bdmvNav}");
            text.AppendLine($"MPLS\t{disc.Playlist}");
            foreach (var input in inputs) text.AppendLine($"{input.Stream.Index}\t{disc.Pid(input.Stream.Index)}");
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private async Task<(bool Ok, int CuesAdded)> ExtractSingleSampleWindowAsync(
        string mediaPath,
        Input[] inputs,
        (double StartSeconds, double DurationSeconds) window,
        string work,
        string tag,
        Dictionary<int, List<string>> rawSamples,
        CancellationToken ct)
    {
        var outputs = new (int StreamIndex, string Format, string OutputPath)[inputs.Length];
        for (int i = 0; i < inputs.Length; i++)
            outputs[i] = (inputs[i].Stream.Index, inputs[i].Format, SampleOutput(work, tag, inputs[i]));
        var args = Recognition.BuildSampleWindowArgs(mediaPath, window, outputs);
        try
        {
            await Tool.Run(encoder.EncoderPath, args, ct, TimeSpan.FromMinutes(3)).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsScanError(ex))
        {
            return (false, 0);
        }

        int cuesAdded = 0;
        foreach (var input in inputs)
        {
            var file = SampleOutput(work, tag, input);
            if (!File.Exists(file)) continue;
            try
            {
                if (!rawSamples.TryGetValue(input.Stream.Index, out var bucket))
                    rawSamples[input.Stream.Index] = bucket = [];
                if (input.Format == "ass")
                {
                    var lines = await File.ReadAllLinesAsync(file, ct).ConfigureAwait(false);
                    bucket.AddRange(lines);
                    cuesAdded += lines.Count(line => line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    var text = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
                    bucket.Add(text);
                    cuesAdded += Recognition.Srt(text).Count();
                }
            }
            catch (Exception ex) when (IsScanError(ex)) { }
        }
        return (true, cuesAdded);
    }

    private static (List<string> Cues, AssEffects Effects) ParseSampledText(string format, List<string>? chunks)
    {
        if (chunks is null || chunks.Count == 0) return ([], AssEffects.None);
        if (format == "ass") return Recognition.Ass(chunks);
        var cues = new List<string>();
        foreach (var chunk in chunks)
            cues.AddRange(Recognition.Srt(chunk));
        return (cues, AssEffects.None);
    }

    private static string Output(string work, Input input) => Path.Combine(work, $"{input.Stream.Index}.{input.Format}");
    private static string SampleOutput(string work, string tag, Input input)
        => Path.Combine(work, $"{tag}_{input.Stream.Index}.{input.Format}");
}
