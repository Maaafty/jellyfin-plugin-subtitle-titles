using System.Globalization;
using System.Text.Json;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.MaftySubtitleTitles;

internal sealed class DiscSubtitleProbe
{
    internal readonly record struct Row(int Index, string Type, string? Codec, string? TimeBase, string? Language,
        bool Default, bool Forced, bool HearingImpaired, bool IsExternal = false);
    private readonly record struct Signature(string Type, string Codec, string TimeBase, string Language,
        bool Default, bool Forced, bool HearingImpaired);
    private readonly record struct Stream(Signature Signature, int Pid);
    private readonly Dictionary<int, Stream> _streams = [];
    private IReadOnlyDictionary<int, string?>? _playlistSubtitles;

    private DiscSubtitleProbe(int playlist) => Playlist = playlist;

    internal int Playlist { get; }
    internal int Pid(int index) => _streams[index].Pid;
    internal bool IsSubtitleInPlaylist(int index) => _playlistSubtitles is null || _playlistSubtitles.ContainsKey(Pid(index));
    internal string? PlaylistLanguage(int index)
        => _playlistSubtitles is not null && _playlistSubtitles.TryGetValue(Pid(index), out var lang) ? lang : null;

    internal static async Task<DiscSubtitleProbe> Read(string ffprobe, string path, IReadOnlyList<MediaStream> rows, CancellationToken ct)
    {
        // 统一归一化 BDMV 根目录（兼容 Jellyfin 路径停在 .../BDMV 的条目），避免 libbluray 打开失败。
        var discRoot = DiscVolume.FolderRoot(path) ?? path;
        // Use the same default bluray: input as Jellyfin. Capture the resolved playlist so the
        // native reader does not independently pick a title (e.g. when durations tie).
        var (output, diagnostics) = await Tool.RunWithDiagnostics(ffprobe,
            ["-hide_banner", "-v", "info", "-probesize", "16777216", "-analyzeduration", "5000000",
                "-skip_estimate_duration_from_pts", "1", "-show_entries",
                "format=format_name:stream=index,codec_type,codec_name,time_base,id:stream_tags=language:stream_disposition=default,forced,hearing_impaired",
                "-of", "json", "bluray:" + discRoot], ct, TimeSpan.FromSeconds(20)).ConfigureAwait(false);
        var probe = Parse(output, diagnostics, rows);
        probe._playlistSubtitles = DiscNavigator.ReadPlaylistSubtitlePids(discRoot, probe.Playlist, ct);
        return probe;
    }

    internal static DiscSubtitleProbe Parse(string output, string diagnostics, IReadOnlyList<MediaStream> rows)
        => Parse(output, diagnostics, rows.Select(ToRow).ToArray());

    internal static DiscSubtitleProbe Parse(string output, string diagnostics, IReadOnlyList<Row> rows)
    {
        int playlist = SelectedPlaylist(diagnostics)
            ?? throw new InvalidDataException("ffprobe did not identify an unambiguous Blu-ray playlist");

        using var json = JsonDocument.Parse(output);
        var root = json.RootElement;
        if (!root.TryGetProperty("format", out var format) || Text(format, "format_name") != "mpegts"
            || !root.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("selected Blu-ray playlist is not MPEG-TS");

        var result = new DiscSubtitleProbe(playlist);
        var pids = new HashSet<int>();
        var sharedPids = new HashSet<int>();
        foreach (var stream in streams.EnumerateArray())
        {
            var type = Text(stream, "codec_type");
            var codec = Codec(type, Text(stream, "codec_name"));
            var tags = stream.TryGetProperty("tags", out var t) ? t : default;
            var disposition = stream.TryGetProperty("disposition", out var d) ? d : default;
            var signature = new Signature(type, codec, Text(stream, "time_base"), Text(tags, "language").ToLowerInvariant(),
                Flag(disposition, "default"), Flag(disposition, "forced"), Flag(disposition, "hearing_impaired"));
            var id = Text(stream, "id");
            if (!stream.TryGetProperty("index", out var index) || !index.TryGetInt32(out int number) || number < 0)
                throw new InvalidDataException("ffprobe returned an invalid Blu-ray stream index or PID");
            bool parsedPid = id.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(id.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int rawPid)
                && rawPid is >= 0x20 and < 0x1fff;
            // 字幕流必须具备合法 MPEG-TS PID（0x20..0x1ffe）；部分蓝光音轨在 ffprobe 中会出现 0x1fff 占位流，不应连坐整盘字幕。
            int pid = parsedPid ? int.Parse(id.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture) : 0;
            if ((type == "subtitle" && !parsedPid) || !result._streams.TryAdd(number, new(signature, pid)))
                throw new InvalidDataException("ffprobe returned an invalid Blu-ray stream index or PID");
            if (pid > 0 && !pids.Add(pid)) sharedPids.Add(pid);
        }

        if (!result.MatchesRows(rows))
            throw new InvalidDataException("ffprobe stream signature does not match the Jellyfin source rows");
        // TrueHD and its AC-3 core can legitimately share an audio PID. A PGS PID must be unique.
        if (result._streams.Values.Any(stream => stream.Signature is { Type: "subtitle", Codec: "pgssub" } && sharedPids.Contains(stream.Pid)))
            throw new InvalidDataException("ffprobe returned a shared Blu-ray PGS PID");
        return result;
    }

    internal static int? SelectedPlaylist(string diagnostics)
    {
        int playlist = -1;
        foreach (var range in diagnostics.AsSpan().Split('\n'))
        {
            var line = diagnostics.AsSpan()[range].TrimEnd();
            if (!line.StartsWith("[bluray @ ", StringComparison.Ordinal)) continue;
            int prefix = line.IndexOf("] selected ", StringComparison.Ordinal);
            if (prefix < 0) continue;
            var selection = line[(prefix + 11)..];
            if (playlist >= 0 || selection.Length != 10 || !selection.EndsWith(".mpls", StringComparison.Ordinal)
                || !int.TryParse(selection[..5], NumberStyles.None, CultureInfo.InvariantCulture, out playlist))
                return null;
        }
        return playlist >= 0 ? playlist : null;
    }

    internal bool MatchesRows(IReadOnlyList<MediaStream> rows) => MatchesRows(rows.Select(ToRow).ToArray());

    internal bool MatchesRows(IReadOnlyList<Row> rows)
    {
        var indices = new HashSet<int>();
        int internalCount = 0;
        foreach (var row in rows)
        {
            if (!indices.Add(row.Index)) return false;
            if (row.IsExternal) continue;
            internalCount++;
            if (row.Type.Length == 0 || !_streams.TryGetValue(row.Index, out var stream)
                || !SignatureMatches(stream.Signature, row.Type, Codec(row.Type, row.Codec), row.TimeBase ?? "",
                    row.Language?.ToLowerInvariant() ?? "", row.Default, row.Forced, row.HearingImpaired))
                return false;
        }
        return internalCount == _streams.Count;
    }

    private static Row ToRow(MediaStream row) => new(
        row.Index,
        row.Type switch
        {
            MediaStreamType.Video => "video", MediaStreamType.Audio => "audio",
            MediaStreamType.Subtitle => "subtitle", MediaStreamType.Data => "data", _ => "",
        },
        row.Codec,
        row.TimeBase,
        row.Language,
        row.IsDefault,
        row.IsForced,
        row.IsHearingImpaired == true,
        row.IsExternal);

    private static bool SignatureMatches(Signature probed, string type, string codec, string timeBase, string language,
        bool isDefault, bool isForced, bool isHearingImpaired)
        => probed.Type == type
            && probed.Codec == codec
            && (timeBase.Length == 0 || probed.TimeBase == timeBase)
            && (probed.Language.Length == 0 || probed.Language == language)
            && probed.Default == isDefault
            && probed.Forced == isForced
            && probed.HearingImpaired == isHearingImpaired;

    private static string Codec(string type, string? value)
    {
        var codec = value?.ToLowerInvariant() ?? "";
        return type != "subtitle" ? codec : codec switch
        {
            "hdmv_pgs_subtitle" or "pgs" => "pgssub", "dvd_subtitle" => "dvdsub", "dvb_subtitle" => "dvbsub",
            _ => codec,
        };
    }

    private static string Text(JsonElement value, string property) => value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty(property, out var entry) && entry.ValueKind == JsonValueKind.String ? entry.GetString()! : "";

    private static bool Flag(JsonElement value, string property) => value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty(property, out var entry) && entry.ValueKind == JsonValueKind.Number && entry.TryGetInt32(out int flag) && flag == 1;
}
