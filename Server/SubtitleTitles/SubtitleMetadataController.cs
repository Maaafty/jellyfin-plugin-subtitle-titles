using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.MaftySubtitleTitles;

/// <summary>
/// 面向普通已登录播放用户的只读字幕识别结果接口，直接返回插件缓存中的干净语言标题与 ASS 特效级别。
/// </summary>
[ApiController]
[Authorize]
[Route("MaftySubtitleTitles/Subtitles/{itemId:guid}/{sourceId:guid}")]
public sealed class SubtitleMetadataController(
    ILibraryManager library,
    IUserManager users,
    IMediaStreamRepository repository,
    IApplicationPaths paths) : ControllerBase
{
    public sealed record TrackInspection(
        int Index,
        string Codec,
        bool IsExternal,
        string? SuggestedTitle,
        string? Effects,
        string? DetectedLanguages,
        string Status,
        int? Pid = null,
        string? OriginalLanguage = null);

    public sealed record InspectionCatalog(TrackInspection[] Tracks, string? DiscPlaylist = null);

    [HttpGet]
    public async Task<ActionResult<InspectionCatalog>> Get(Guid itemId, Guid sourceId, CancellationToken ct)
    {
        if (!TryResolveSource(itemId, sourceId, out var sourcePath, out var isDisc)) return NotFound();
        var recordPath = Path.Combine(paths.DataPath, ScanTask.StateDirectory, sourceId.ToString("N") + ".json");
        FileStream file;
        try { file = System.IO.File.OpenRead(recordPath); }
        catch (FileNotFoundException) { return new InspectionCatalog([]); }
        catch (DirectoryNotFoundException) { return new InspectionCatalog([]); }
        await using var opened = file;
        ScanTask.ScanRecord? record;
        try
        {
            record = await JsonSerializer.DeserializeAsync<ScanTask.ScanRecord>(opened, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (JsonException) { return new InspectionCatalog([]); }
        if (record is null || record.SourceIssue is not null) return new InspectionCatalog([]);

        var streams = repository.GetMediaStreams(new MediaStreamQuery { ItemId = sourceId });
        // 核对文件大小、修改时间与流表指纹，外挂字幕或视频文件被替换后立即失效回退原标题。
        if (!ScanTask.IsRecordFresh(record, sourcePath, streams, isDisc)) return new InspectionCatalog([]);

        var subtitleStreams = streams.Where(s => s.Type == MediaStreamType.Subtitle).ToDictionary(s => s.Index);
        var describedAll = PreviewController.DescribeAllTracks(record, streams);
        var inspections = new List<TrackInspection>();
        foreach (var described in describedAll)
        {
            if (described.Status != "detected") continue;
            var stream = subtitleStreams[described.Index];
            var track = Array.Find(record.Tracks, edit => edit.Index == stream.Index && edit.Codec == stream.Codec);
            inspections.Add(new TrackInspection(
                stream.Index,
                described.Codec,
                stream.IsExternal,
                described.DetectedTitle,
                described.Effects,
                track?.Languages,
                described.Status,
                track?.Pid,
                stream.Language));
        }

        return new InspectionCatalog(inspections.ToArray(), record.DiscPlaylist);
    }

    private bool TryResolveSource(Guid itemId, Guid sourceId, out string? sourcePath, out bool isDisc)
    {
        sourcePath = null;
        isDisc = false;
        if (!Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var userId) || userId == Guid.Empty
            || users.GetUserById(userId) is not { } user || !user.HasPermission(PermissionKind.EnableMediaPlayback)
            || library.GetItemById<Video>(itemId, user) is not { } item)
            return false;
        var source = item.GetMediaSources(false).FirstOrDefault(s => Guid.TryParse(s.Id, out var id) && id == sourceId);
        if (source?.Path is null || (sourceId != itemId && library.GetItemById<Video>(sourceId, user) is null))
            return false;
        sourcePath = source.Path;
        isDisc = DiscVolume.IsDisc(source.Path);
        return true;
    }
}
