using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.MaftySubtitleTitles;

public sealed record DiscAudioTrack(string Codec, string? Channels, string? Language, int? Pid = null);
public sealed record DiscEdition(string Playlist, string? Name, string Evidence, double DurationSeconds, string ContentGroup,
    string Status, int? DolbyVisionProfile, string? EnhancementLayer = null, int Chapters = 0,
    DiscAudioTrack[]? AudioTracks = null, string[]? SubtitleLanguages = null,
    string? VideoCodec = null, int? Width = null, int? Height = null, double? FrameRate = null,
    string? DynamicRange = null, string[]? ImmersiveAudio = null, int[]? SubtitlePids = null);
public sealed record DiscEditionCatalog(DiscEdition[] Editions);

internal sealed class DiscEditionStore(string dataPath)
{
    internal const string StateDirectory = "mafty-disc-editions-v1";
    private const int CurrentProbeVersion = 6;
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> SourceLocks = new();
    private readonly string _folder = Path.Combine(dataPath, StateDirectory);

    private sealed record Probe(string Fingerprint, DiscProbe.Result Result, int Version = 1);
    private sealed record StoreDocument(string? NavigationFingerprint, DiscNavigator.Edition[]? Editions, Dictionary<string, Probe> Probes);

    private static SemaphoreSlim LockFor(Guid id) => SourceLocks.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));

    internal readonly record struct OverviewSummary(bool HasResult, string State, string? DolbyVisionLabel);

    internal async Task<DiscEditionCatalog> Describe(string path, Guid id, CancellationToken ct)
    {
        var document = await Read(id, ct).ConfigureAwait(false);
        var navStamp = NavigationFingerprint(path);
        DiscNavigator.Edition[] editions;
        if (navStamp is not null && document.NavigationFingerprint == navStamp && document.Editions is not null)
        {
            editions = document.Editions;
        }
        else
        {
            // 先取指纹再打开卷，避免打开前后的原子换盘把旧卷目录绑定到新文件指纹下。
            var navStampBefore = NavigationFingerprint(path);
            using var volume = DiscVolume.OpenVolume(path);
            if (volume is null) return new([]);
            editions = DiscNavigator.Read(volume, ct);
            // 目录复制未完成时可能暂时读出空列表；打开期间若文件已变更则丢弃不落盘。
            if (navStampBefore is not null && editions.Length > 0 && NavigationFingerprint(path) == navStampBefore)
            {
                var gate = LockFor(id);
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (NavigationFingerprint(path) == navStampBefore)
                    {
                        var latest = await Read(id, ct).ConfigureAwait(false);
                        // 仅保留与当前盘播放列表及文件指纹均一致的探针，防止同路径换盘且同名 00800.mpls 继承旧盘 DV 结果。
                        var validFingerprints = editions.ToDictionary(e => e.Playlist, e => Fingerprint(path, e), StringComparer.Ordinal);
                        var prunedProbes = latest.Probes
                            .Where(kv => validFingerprints.TryGetValue(kv.Key, out var expectedFp)
                                && !string.IsNullOrEmpty(expectedFp)
                                && string.Equals(expectedFp, kv.Value.Fingerprint, StringComparison.Ordinal))
                            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
                        var merged = new StoreDocument(navStampBefore, editions, prunedProbes);
                        await Save(id, merged, ct).ConfigureAwait(false);
                        document = merged;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 只读展示路径下缓存落盘失败不阻断返回。
                }
                finally
                {
                    gate.Release();
                }
            }
        }

        return new(editions.Select(edition =>
        {
            var stamp = Fingerprint(path, edition);
            var result = stamp is not null && document.Probes.TryGetValue(edition.Playlist, out var value) && value.Fingerprint == stamp
                ? value.Result : null;
            return ToPublicEdition(edition, result);
        }).ToArray());
    }

    internal Task Scan(string ffprobe, string path, Guid id, Action<string, string, int?, string?> report, CancellationToken ct)
        => Scan(path, id, report, (discPath, playlist, token) => DiscProbe.InspectPlaylist(ffprobe, discPath, playlist, token), ct);

    internal async Task Scan(
        string path,
        Guid id,
        Action<string, string, int?, string?> report,
        Func<string, int, CancellationToken, Task<DiscProbe.Result>> inspectPlaylist,
        CancellationToken ct)
    {
        // 打开卷前先取导航指纹，提交写盘前再复核，杜绝扫描中途原子替换 ISO 把旧目录存到新盘名下。
        var navStamp = NavigationFingerprint(path);
        using var volume = DiscVolume.OpenVolume(path);
        if (volume is null) { report("—", "file-unavailable", null, null); return; }
        var editions = DiscNavigator.Read(volume, ct);
        if (navStamp is not null && NavigationFingerprint(path) != navStamp)
        {
            report("—", "source-changed", null, null);
            return;
        }
        var document = await Read(id, ct).ConfigureAwait(false);
        var existingProbes = document.Probes;
        var updatedProbes = new Dictionary<string, Probe>(StringComparer.Ordinal);
        bool navChanged = navStamp is not null && editions.Length > 0
            && (document.NavigationFingerprint != navStamp || document.Editions is null);

        // 优先探测全部有光盘证据的正片版本；无证据时仅探测排序最靠前的一个候选。
        var selected = editions.Where(edition => edition.Evidence != "candidate").ToArray();
        if (selected.Length == 0) selected = editions.Take(1).ToArray();
        foreach (var edition in selected)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryPlaylist(edition.Playlist, out int playlist) || Fingerprint(path, edition) is not { } stamp) continue;
            if (existingProbes.TryGetValue(edition.Playlist, out var cached) && cached.Fingerprint == stamp
                && cached.Result.Status != "failed"
                && !NeedsProbeRefresh(cached))
            {
                report(edition.Playlist, cached.Result.Status, cached.Result.Profile, cached.Result.EnhancementLayer);
                continue;
            }
            DiscProbe.Result result;
            try
            {
                result = await inspectPlaylist(DiscVolume.FolderRoot(path) ?? path, playlist, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException or TimeoutException or System.ComponentModel.Win32Exception)
            { result = new("failed"); }
            if (Fingerprint(path, edition) != stamp)
            {
                report(edition.Playlist, "source-changed", null, null);
                continue;
            }
            updatedProbes[edition.Playlist] = new(stamp, result, CurrentProbeVersion);
            report(edition.Playlist, result.Status, result.Profile, result.EnhancementLayer);
        }
        if (!navChanged && updatedProbes.Count == 0) return;

        var gate = LockFor(id);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 提交前再次核对光盘指纹，若期间被替换则放弃落盘本次旧导航结果。
            if (navStamp is not null && NavigationFingerprint(path) != navStamp)
            {
                report("—", "source-changed", null, null);
                return;
            }
            var latest = await Read(id, ct).ConfigureAwait(false);
            var validFingerprints = editions.Length > 0
                ? editions.ToDictionary(e => e.Playlist, e => Fingerprint(path, e), StringComparer.Ordinal)
                : null;
            var mergedProbes = new Dictionary<string, Probe>(StringComparer.Ordinal);
            foreach (var entry in latest.Probes)
            {
                // 换盘重扫后仅保留当前盘仍存在且指纹一致的探测记录，防止总览残留旧盘 DV 徽标。
                if (validFingerprints is not null
                    && (!validFingerprints.TryGetValue(entry.Key, out var expectedFp) || expectedFp != entry.Value.Fingerprint))
                    continue;
                mergedProbes[entry.Key] = entry.Value;
            }
            foreach (var entry in updatedProbes)
            {
                if (validFingerprints is not null && !validFingerprints.ContainsKey(entry.Key)) continue;
                mergedProbes[entry.Key] = entry.Value;
            }
            var finalNavStamp = editions.Length > 0 ? navStamp : latest.NavigationFingerprint;
            var finalEditions = editions.Length > 0 ? editions : latest.Editions;
            await Save(id, new StoreDocument(finalNavStamp, finalEditions, mergedProbes), ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static bool NeedsProbeRefresh(Probe cached) =>
        cached.Version < CurrentProbeVersion
        && (cached.Result.Status == "unknown"
            || (cached.Result.Status == "confirmed" && cached.Result.Profile == 7)
            || (cached.Result.VideoCodec is null && cached.Result.Width is null));

    private static DiscEdition ToPublicEdition(DiscNavigator.Edition edition, DiscProbe.Result? result)
    {
        var audio = edition.AudioTracks is { Length: > 0 } tracks
            ? tracks.Select(track => new DiscAudioTrack(track.Codec, track.Channels, track.Language, track.Pid)).ToArray()
            : null;
        var subtitles = edition.SubtitleLanguages is { Length: > 0 } langs ? langs : null;
        var subtitlePids = edition.SubtitlePids is { Length: > 0 } pids && subtitles is not null && pids.Length == subtitles.Length
            ? pids : null;
        return new DiscEdition(edition.Playlist, edition.Name, edition.Evidence, edition.DurationSeconds, edition.ContentGroup,
            result?.Status ?? "not-scanned", result?.Profile, result?.EnhancementLayer, edition.Chapters, audio, subtitles,
            result?.VideoCodec, result?.Width, result?.Height, result?.FrameRate, result?.DynamicRange, result?.ImmersiveAudio,
            subtitlePids);
    }

    private async Task Save(Guid id, StoreDocument document, CancellationToken ct)
    {
        Directory.CreateDirectory(_folder);
        var file = PathFor(id);
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(document), ct).ConfigureAwait(false);
            File.Move(temp, file, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private async Task<StoreDocument> Read(Guid id, CancellationToken ct)
    {
        try
        {
            var json = await File.ReadAllTextAsync(PathFor(id), ct).ConfigureAwait(false);
            using var parsed = JsonDocument.Parse(json);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                return new(null, null, []);
            if (parsed.RootElement.TryGetProperty("Probes", out _))
            {
                var doc = JsonSerializer.Deserialize<StoreDocument>(json);
                return doc is null ? new(null, null, []) : doc with { Probes = doc.Probes ?? [] };
            }
            // 兼容旧版缓存文件（顶层直接是 Dictionary<string, Probe>）。
            var legacy = JsonSerializer.Deserialize<Dictionary<string, Probe>>(json) ?? [];
            return new(null, null, legacy);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        { return new(null, null, []); }
    }

    /// <summary>
    /// 供管理总览读取光盘探测摘要：强制核对当前磁盘导航指纹与每条播放列表探针指纹，
    /// 换盘或新盘尚未探测时统一返回未探测（pending），绝不继承旧盘 DV 徽标，也不误报无 DV。
    /// </summary>
    internal static OverviewSummary SummarizeForSource(string jsonPath, string? sourcePath)
    {
        if (string.IsNullOrEmpty(sourcePath) || !File.Exists(jsonPath))
            return new(false, "pending", null);

        var currentNav = NavigationFingerprint(sourcePath);
        if (string.IsNullOrEmpty(currentNav))
            return new(false, "pending", null);

        try
        {
            var json = File.ReadAllText(jsonPath);
            using var parsed = JsonDocument.Parse(json);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object
                || !parsed.RootElement.TryGetProperty("Probes", out _))
                return new(false, "pending", null);

            var doc = JsonSerializer.Deserialize<StoreDocument>(json);
            if (doc is null
                || string.IsNullOrEmpty(doc.NavigationFingerprint)
                || !string.Equals(doc.NavigationFingerprint, currentNav, StringComparison.Ordinal)
                || doc.Editions is not { Length: > 0 }
                || doc.Probes is not { Count: > 0 })
                return new(false, "pending", null);

            string? bestDv = null;
            bool anyMatched = false, anyNoEl = false, anyFailed = false, anyUnknown = false;
            foreach (var edition in doc.Editions)
            {
                if (!doc.Probes.TryGetValue(edition.Playlist, out var probe)
                    || string.IsNullOrEmpty(probe.Fingerprint))
                    continue;
                var expectedFp = Fingerprint(sourcePath, edition);
                if (string.IsNullOrEmpty(expectedFp)
                    || !string.Equals(expectedFp, probe.Fingerprint, StringComparison.Ordinal))
                    continue;

                anyMatched = true;
                var res = probe.Result;
                if (res.Status == "confirmed")
                {
                    bestDv = res.Profile is int pf
                        ? (string.IsNullOrEmpty(res.EnhancementLayer) ? $"DV P{pf}" : $"DV P{pf} {res.EnhancementLayer}")
                        : "DV";
                }
                else if (res.Status == "no-enhancement-layer") anyNoEl = true;
                else if (res.Status == "failed") anyFailed = true;
                else if (res.Status == "unknown") anyUnknown = true;
            }

            if (!anyMatched) return new(false, "pending", null);
            if (bestDv is not null) return new(true, "dv", bestDv);
            if (anyNoEl) return new(true, "no-dv", null);
            if (anyFailed) return new(true, "failed", null);
            if (anyUnknown) return new(true, "unknown", null);
            return new(true, "unknown", null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(false, "pending", null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new(true, "failed", null);
        }
    }

    private string PathFor(Guid id) => Path.Combine(_folder, id.ToString("N") + ".json");

    /// <summary>
    /// 轻量计算光盘导航指纹：ISO 仅检查单文件元数据，BDMV 仅检查关键索引与播放列表目录元数据，避免反复打开光盘。
    /// </summary>
    internal static string? NavigationFingerprint(string path)
    {
        if (DiscVolume.FolderRoot(path) is not { } root)
        {
            var stamp = DiscVolume.Stamp.Read(path);
            return stamp is null ? null : FormattableString.Invariant($"iso-v3\n{stamp.Path}\n{stamp.Size}\n{stamp.Modified}");
        }

        var fields = new StringBuilder("bdmv-v3\n").Append(root).Append('\n');
        AppendOptional(Path.Combine(root, "BDMV", "index.bdmv"));
        AppendOptional(Path.Combine(root, "BDMV", "MovieObject.bdmv"));
        AppendDirectory(Path.Combine(root, "BDMV", "PLAYLIST"), "*.mpls");
        AppendDirectory(Path.Combine(root, "BDMV", "STREAM"), "*.m2ts");
        AppendJarMetadata(Path.Combine(root, "BDMV", "JAR"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fields.ToString())));

        void AppendOptional(string file)
        {
            if (DiscVolume.Stamp.Read(file) is { } stamp)
                fields.Append(stamp.Path).Append('\n').Append(stamp.Size).Append('\n').Append(stamp.Modified).Append('\n');
        }

        void AppendDirectory(string directory, string pattern)
        {
            if (!Directory.Exists(directory)) return;
            foreach (var file in Directory.EnumerateFiles(directory, pattern).Order(StringComparer.Ordinal))
                AppendOptional(file);
        }

        void AppendJarMetadata(string jarDir)
        {
            if (!Directory.Exists(jarDir)) return;
            foreach (var sub in Directory.EnumerateDirectories(jarDir).Order(StringComparer.Ordinal))
            {
                foreach (var file in Directory.EnumerateFiles(sub).Order(StringComparer.Ordinal))
                {
                    var name = Path.GetFileName(file);
                    if (name.Equals("playlists.xml", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("bluray_project.bin", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("playbackconfig.xml", StringComparison.OrdinalIgnoreCase))
                        AppendOptional(file);
                }
            }
        }
    }

    private static string? Fingerprint(string path, DiscNavigator.Edition edition)
    {
        if (DiscVolume.FolderRoot(path) is not { } root)
        {
            var stamp = DiscVolume.Stamp.Read(path);
            return stamp is null ? null : FormattableString.Invariant($"{stamp.Path}\n{stamp.Size}\n{stamp.Modified}");
        }
        var fields = new StringBuilder(root).Append('\n');
        if (!Append(Path.Combine(root, "BDMV", "PLAYLIST", edition.Playlist))) return null;
        foreach (var clip in edition.Clips.Distinct(StringComparer.Ordinal))
            if (!Append(Path.Combine(root, "BDMV", "STREAM", clip + ".m2ts"))) return null;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fields.ToString())));

        bool Append(string file)
        {
            if (DiscVolume.Stamp.Read(file) is not { } stamp) return false;
            fields.Append(stamp.Path).Append('\n').Append(stamp.Size).Append('\n').Append(stamp.Modified).Append('\n');
            return true;
        }
    }

    internal static bool TryPlaylist(string name, out int number)
    {
        number = 0;
        return name.Length == 10 && name.EndsWith(".mpls", StringComparison.Ordinal)
            && int.TryParse(name.AsSpan(0, 5), NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }
}
