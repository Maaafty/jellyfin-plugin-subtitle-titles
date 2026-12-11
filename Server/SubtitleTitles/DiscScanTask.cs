using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MaftySubtitleTitles;

public sealed class DiscScanTask(ILibraryManager library, IMediaEncoder encoder, IApplicationPaths paths, ILogger<DiscScanTask> log) : IScheduledTask
{
    public string Name => "Identify Blu-ray editions and Dolby Vision";
    public string Key => "MaftyDiscVision";
    public string Description => "Inspect playlists on local Blu-ray ISO and BDMV sources in the selected libraries without decoding video.";
    public string Category => "Library";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("Plugin not initialized");
        var config = plugin.Configuration;
        var folders = library.GetVirtualFolders().Select(folder => Guid.TryParse(folder.ItemId, out var id) ? id : Guid.Empty).ToHashSet();
        var selected = config.LibraryIds.Distinct().ToArray();
        if (selected.Length == 0 || selected.Any(id => id == Guid.Empty || !folders.Contains(id)))
        {
            log.LogWarning("Select media libraries in {PluginName} before running the Blu-ray task", Plugin.DisplayName);
            return;
        }
        using var fullRun = ScanCoordinator.EnterFullDiscScan();
        var store = new DiscEditionStore(paths.DataPath);
        var query = new InternalItemsQuery { AncestorIds = selected, Recursive = true, IsVirtualItem = false,
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode], Limit = 200 };
        int total = library.GetCount(query), done = 0;
        var seen = new HashSet<Guid>();
        var runScope = ScanProgressHub.BeginFullRun("disc", total);
        string finishStatus = "Completed";
        try
        {
            while (true)
            {
                var items = library.GetItemList(query);
                if (items.Count == 0) break;
                foreach (var item in items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bool probedAny = false;
                    foreach (var source in item.GetMediaSources(false))
                    {
                        if (!DiscVolume.IsDisc(source.Path) || !Guid.TryParse(source.Id, out var id) || !seen.Add(id)) continue;
                        probedAny = true;
                        var path = source.Path!;
                        var fileName = Path.GetFileName(path);
                        var poster = item is Video { PrimaryVersionId: { } primaryId } ? library.GetItemById(primaryId) ?? item : item;
                        Guid? imageId = poster.HasImage(ImageType.Primary) ? poster.Id : null;
                        ScanProgressHub.ItemStarted("disc", poster.Id, id, imageId, item.Name, fileName, 0, done, total, "discProbe");
                        string? bestDv = null;
                        string discState = "no-dv";
                        int playlistCount = 0;
                        try
                        {
                            await ScanCoordinator.WithDiscLockAsync(id, () =>
                                store.Scan(encoder.ProbePath, path, id, (playlist, status, profile, layer) =>
                                {
                                    playlistCount++;
                                    log.LogInformation("Blu-ray result: {Title} [{File}, source {SourceId}, {Playlist}] – {Status}, Dolby Vision profile {Profile} ({Layer})",
                                        item.Name, fileName, id, playlist, status, profile, layer ?? "—");
                                    if (status == "confirmed")
                                    {
                                        discState = "dv";
                                        bestDv = profile is int pf ? (string.IsNullOrEmpty(layer) ? $"DV P{pf}" : $"DV P{pf} {layer}") : "DV";
                                    }
                                    else if (status == "failed" && discState != "dv") discState = "failed";
                                    else if (status == "unknown" && discState == "no-dv") discState = "unknown";
                                    ScanProgressHub.TrackDone("disc", poster.Id, id, item.Name, fileName, null, playlistCount, playlistCount, "BD",
                                        bestDv ?? (status == "no-enhancement-layer" ? "无杜比视界增强层" : status), null, status, detail: playlist);
                                }, cancellationToken),
                                cancellationToken).ConfigureAwait(false);
                            ScanProgressHub.ItemDone("disc", poster.Id, id, imageId, item.Name, fileName, done + 1, total,
                                discState: discState, dolbyVisionLabel: bestDv, recordInFeed: playlistCount > 0);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            log.LogWarning(ex, "Blu-ray probe failed: {Title} [{File}, source {SourceId}]", item.Name, fileName, id);
                            ScanProgressHub.ItemDone("disc", poster.Id, id, imageId, item.Name, fileName, done + 1, total,
                                discState: "failed", detail: ex.Message);
                        }
                    }
                    done++;
                    if (!probedAny) ScanProgressHub.ProgressTick("disc", done, total);
                    progress.Report(Math.Min(99, 100.0 * done / Math.Max(1, total)));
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
            ScanProgressHub.EndRun(runScope, "disc", finishStatus, done, total);
        }
    }
}

