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
/// 面向普通已登录播放用户的只读字幕识别结果接口，客户端无需插件修改 Jellyfin 数据库即可读取建议标题与 ASS 特效标记。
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
        string Status);

    public sealed record InspectionCatalog(TrackInspection[] Tracks);

    [HttpGet]
    public async Task<ActionResult<InspectionCatalog>> Get(Guid itemId, Guid sourceId, CancellationToken ct)
    {
        if (ResolveSourcePath(itemId, sourceId) is not { } sourcePath) return NotFound();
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
        var identities = record.TitleHistory is { Length: > 0 }
            ? ScanTask.UniqueIdentities(sourcePath, streams) : null;

        var inspections = new List<TrackInspection>();
        foreach (var stream in streams.Where(s => s.Type == MediaStreamType.Subtitle).OrderBy(s => s.Index))
        {
            var described = PreviewController.DescribeTrack(record, identities?.GetValueOrDefault(stream.Index), stream);
            if (described.Status is "skipped" or "failed" or "notScanned" or "insufficient") continue;
            // 若用户手动改过标题或语言冲突，不覆盖标题，但仍可透传已检测到的 ASS 特效状态。
            var suggestedTitle = described.Status is "manual" or "conflict" ? null : described.Suggested;
            var track = Array.Find(record.Tracks, edit => edit.Index == stream.Index && edit.Codec == stream.Codec);
            inspections.Add(new TrackInspection(
                stream.Index,
                described.Codec,
                stream.IsExternal,
                suggestedTitle,
                described.Effects,
                track?.Languages,
                described.Status));
        }

        return new InspectionCatalog(inspections.ToArray());
    }

    private string? ResolveSourcePath(Guid itemId, Guid sourceId)
    {
        if (!Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var userId) || userId == Guid.Empty
            || users.GetUserById(userId) is not { } user || !user.HasPermission(PermissionKind.EnableMediaPlayback)
            || library.GetItemById<Video>(itemId, user) is not { } item)
            return null;
        var source = item.GetMediaSources(false).FirstOrDefault(s => Guid.TryParse(s.Id, out var id) && id == sourceId);
        if (source?.Path is not { } path || (sourceId != itemId && library.GetItemById<Video>(sourceId, user) is null))
            return null;
        return path;
    }
}
