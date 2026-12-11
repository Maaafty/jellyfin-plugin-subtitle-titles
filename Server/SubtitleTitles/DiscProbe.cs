using System.Globalization;
using System.Text.Json;

namespace Jellyfin.Plugin.MaftySubtitleTitles;

internal static class DiscProbe
{
    internal sealed record VideoSpecs(
        string? VideoCodec = null,
        int? Width = null,
        int? Height = null,
        double? FrameRate = null,
        string? DynamicRange = null,
        string[]? ImmersiveAudio = null);

    internal sealed record Result(
        string Status,
        int? Profile = null,
        int? VerifiedPlaylist = null,
        string? EnhancementLayer = null,
        string? VideoCodec = null,
        int? Width = null,
        int? Height = null,
        double? FrameRate = null,
        string? DynamicRange = null,
        string[]? ImmersiveAudio = null);

    private const string BasePid = "0x1011";
    private const string EnhancementPid = "0x1015";

    internal static async Task<Result> InspectPlaylist(string ffprobe, string path, int playlist, CancellationToken ct)
    {
        var input = "bluray:" + path;
        var selected = playlist.ToString(CultureInfo.InvariantCulture);
        string[] bounds = ["-playlist", selected, "-probesize", "16777216", "-analyzeduration", "5000000",
            "-skip_estimate_duration_from_pts", "1"];
        using var streams = JsonDocument.Parse(await Tool.Run(ffprobe,
            ["-v", "error", ..bounds, "-show_streams", "-of", "json", input], ct, TimeSpan.FromSeconds(20)).ConfigureAwait(false));
        var streamList = streams.RootElement.GetProperty("streams");
        var specs = ExtractSpecs(streamList);
        if (ClassifyStreams(streamList, playlist, specs) is { } immediate) return immediate;

        // 存在第二个 HEVC 流并不代表一定是杜比视界；锁定到同一播放列表探测 0x1015 数据包里的 RPU。
        using var packets = JsonDocument.Parse(await Tool.Run(ffprobe, ["-v", "error", ..bounds,
            "-read_intervals", "%+#96",
            "-select_streams", "i:" + EnhancementPid, "-show_packets", "-show_data", "-show_entries", "packet=data", "-of", "json", input], ct, TimeSpan.FromSeconds(20)).ConfigureAwait(false));
        if (packets.RootElement.TryGetProperty("packets", out var found))
        {
            bool hasRpu = false;
            foreach (var packet in found.EnumerateArray())
            {
                if (!packet.TryGetProperty("data", out var data)) continue;
                var dump = data.GetString() ?? "";
                if (!HasRpu(dump)) continue;
                hasRpu = true;
                if (ParseEnhancementLayer(dump) is { } layer)
                    return WithSpecs(new("confirmed", 7, playlist, layer), specs);
            }
            if (hasRpu) return WithSpecs(new("confirmed", 7, playlist), specs);
        }
        return WithSpecs(new("unknown"), specs);
    }

    internal static Result? ClassifyStreams(JsonElement streams, int playlist) =>
        ClassifyStreams(streams, playlist, ExtractSpecs(streams));

    internal static Result? ClassifyStreams(JsonElement streams, int playlist, VideoSpecs specs)
    {
        bool hasHevcBase = false;
        bool hasNonHevcBase = false;
        bool hasHevcEnhancement = false;
        foreach (var stream in streams.EnumerateArray())
        {
            if (!stream.TryGetProperty("id", out var idProp) || !stream.TryGetProperty("codec_name", out var codecProp))
                continue;
            var id = idProp.GetString();
            var codec = codecProp.GetString();
            if (string.Equals(id, BasePid, StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(codec, "hevc", StringComparison.OrdinalIgnoreCase))
                    hasHevcBase = true;
                else if (codec is "h264" or "vc1" or "mpeg2video")
                    hasNonHevcBase = true;
            }
            else if (string.Equals(id, EnhancementPid, StringComparison.OrdinalIgnoreCase)
                && string.Equals(codec, "hevc", StringComparison.OrdinalIgnoreCase))
            {
                hasHevcEnhancement = true;
            }
        }
        // 1080p 标准蓝光（H.264 / VC-1 / MPEG-2）不含 UHD 杜比视界增强层，直接返回明确结论而非 unknown。
        if (!hasHevcBase)
            return WithSpecs(hasNonHevcBase ? new("no-enhancement-layer", VerifiedPlaylist: playlist) : new("unknown"), specs);
        if (!hasHevcEnhancement)
            return WithSpecs(new("no-enhancement-layer", VerifiedPlaylist: playlist), specs);
        return null;
    }

    internal static VideoSpecs ExtractSpecs(JsonElement streams)
    {
        JsonElement? baseVideo = null;
        JsonElement? firstVideo = null;
        var immersive = new List<string>();
        bool hasAtmos = false;
        bool hasDtsX = false;

        foreach (var stream in streams.EnumerateArray())
        {
            var codecType = TryString(stream, "codec_type");
            if (string.Equals(codecType, "video", StringComparison.OrdinalIgnoreCase))
            {
                firstVideo ??= stream;
                if (string.Equals(TryString(stream, "id"), BasePid, StringComparison.OrdinalIgnoreCase))
                    baseVideo = stream;
            }
            else if (string.Equals(codecType, "audio", StringComparison.OrdinalIgnoreCase))
            {
                var profile = TryString(stream, "profile");
                if (!hasAtmos && ContainsToken(profile, "atmos"))
                {
                    hasAtmos = true;
                    immersive.Add("Dolby Atmos");
                }
                if (!hasDtsX && (ContainsToken(profile, "dts:x") || ContainsToken(profile, "dts-x")))
                {
                    hasDtsX = true;
                    immersive.Add("DTS:X");
                }
            }
        }

        var chosen = baseVideo ?? firstVideo;
        string? videoCodec = null;
        int? width = null;
        int? height = null;
        double? frameRate = null;
        string? dynamicRange = null;

        if (chosen is { } video)
        {
            videoCodec = NormalizeVideoCodec(TryString(video, "codec_name"));
            if (video.TryGetProperty("width", out var w) && w.TryGetInt32(out int wv) && wv > 0) width = wv;
            if (video.TryGetProperty("height", out var h) && h.TryGetInt32(out int hv) && hv > 0) height = hv;
            frameRate = ParseFrameRate(TryString(video, "avg_frame_rate"))
                ?? ParseFrameRate(TryString(video, "r_frame_rate"));
            dynamicRange = ClassifyDynamicRange(video, videoCodec, width, height);
        }

        return new VideoSpecs(
            VideoCodec: videoCodec,
            Width: width,
            Height: height,
            FrameRate: frameRate,
            DynamicRange: dynamicRange,
            ImmersiveAudio: immersive.Count > 0 ? immersive.ToArray() : null);
    }

    private static Result WithSpecs(Result result, VideoSpecs specs) => result with
    {
        VideoCodec = specs.VideoCodec,
        Width = specs.Width,
        Height = specs.Height,
        FrameRate = specs.FrameRate,
        DynamicRange = specs.DynamicRange,
        ImmersiveAudio = specs.ImmersiveAudio,
    };

    private static string? ClassifyDynamicRange(JsonElement video, string? codec, int? width, int? height)
    {
        if (video.TryGetProperty("side_data_list", out var sides) && sides.ValueKind == JsonValueKind.Array)
        {
            foreach (var side in sides.EnumerateArray())
            {
                var type = TryString(side, "side_data_type");
                if (ContainsToken(type, "2094-40") || ContainsToken(type, "hdr10+"))
                    return "HDR10+";
            }
        }
        var transfer = TryString(video, "color_transfer");
        if (string.Equals(transfer, "smpte2084", StringComparison.OrdinalIgnoreCase)) return "HDR10";
        if (string.Equals(transfer, "arib-std-b67", StringComparison.OrdinalIgnoreCase)) return "HLG";
        return codec is not null || (width > 0 && height > 0) ? "SDR" : null;
    }

    private static string? NormalizeVideoCodec(string? codec) => codec?.ToLowerInvariant() switch
    {
        "hevc" or "h265" => "HEVC",
        "h264" or "avc" => "H.264",
        "vc1" => "VC-1",
        "mpeg2video" => "MPEG-2",
        "av1" => "AV1",
        { Length: > 0 } other => other.ToUpperInvariant(),
        _ => null,
    };

    private static double? ParseFrameRate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var slash = raw.IndexOf('/');
        if (slash > 0 && slash < raw.Length - 1)
        {
            if (double.TryParse(raw.AsSpan(0, slash), NumberStyles.Float, CultureInfo.InvariantCulture, out double num)
                && double.TryParse(raw.AsSpan(slash + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out double den)
                && num > 0 && den > 0)
            {
                double fps = num / den;
                if (fps is >= 1 and <= 240) return Math.Round(fps, 3);
            }
            return null;
        }
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double direct) && direct is >= 1 and <= 240)
            return Math.Round(direct, 3);
        return null;
    }

    private static string? TryString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static bool ContainsToken(string? text, string token) =>
        !string.IsNullOrEmpty(text) && text.Contains(token, StringComparison.OrdinalIgnoreCase);

    internal static bool HasRpu(string dump)
    {
        // 跨行匹配 6 字节 Annex-B 杜比视界 RPU 签名（00 00 01 7c 01 19），忽略右侧 ASCII 列。
        const ulong mask = 0xffffffffffff;
        const ulong rpu = 0x0000017c0119;
        ulong window = 0;
        int count = 0;
        foreach (var row in dump.AsSpan().Split('\n'))
        {
            var line = dump.AsSpan()[row];
            if (line.Length < 12 || !line[8..].StartsWith(": ", StringComparison.Ordinal)) continue;
            var payload = line[10..];
            int ascii = payload.IndexOf("  ", StringComparison.Ordinal);
            if (ascii >= 0) payload = payload[..ascii];
            for (int i = 0; i + 1 < payload.Length;)
            {
                if (payload[i] == ' ') { i++; continue; }
                int high = Hex(payload[i++]), low = Hex(payload[i++]);
                if (high < 0 || low < 0) break;
                window = ((window << 8) | (uint)((high << 4) | low)) & mask;
                if (++count >= 6 && window == rpu) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 从 ffprobe 数据包 hex dump 中提取首个杜比视界 UNSPEC62 RPU 头，区分增强层是 FEL 还是 MEL。
    /// </summary>
    internal static string? ParseEnhancementLayer(string dump)
    {
        var bytes = ExtractHexDumpBytes(dump);
        return ParseEnhancementLayerFromAnnexB(bytes);
    }

    internal static string? ParseEnhancementLayerFromAnnexB(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i + 6 < data.Length; i++)
        {
            if (data[i] != 0x00 || data[i + 1] != 0x00 || data[i + 2] != 0x01
                || data[i + 3] != 0x7c || data[i + 4] != 0x01 || data[i + 5] != 0x19)
                continue;

            int payloadStart = i + 6;
            int payloadEnd = data.Length;
            for (int j = payloadStart; j + 2 < data.Length; j++)
            {
                if (data[j] == 0x00 && data[j + 1] == 0x00 && (data[j + 2] == 0x01 || (j + 3 < data.Length && data[j + 2] == 0x00 && data[j + 3] == 0x01)))
                {
                    payloadEnd = j;
                    break;
                }
            }
            if (ParseRpuHeaderEnhancementLayer(data[payloadStart..payloadEnd]) is { } layer)
                return layer;
        }
        return null;
    }

    /// <summary>
    /// 解析 rpu_nal_prefix (0x19) 之后的完整 RPU 头、mapping 与 NLQ 参数，参照 dovi_tool 规范区分 Profile 7 FEL 与 MEL；
    /// 证据不足或无法解析 NLQ 时返回 null（仅报告 Profile 7，不误标 FEL）。
    /// </summary>
    internal static string? ParseRpuHeaderEnhancementLayer(ReadOnlySpan<byte> escapedPayload)
    {
        // 剥离 HEVC 防竞争字节（00 00 03 -> 00 00），上限 4KB 足以覆盖完整 RPU。
        int maxLen = Math.Min(escapedPayload.Length, 4096);
        byte[] rbsp = new byte[maxLen];
        int length = 0;
        int zeros = 0;
        for (int i = 0; i < escapedPayload.Length && length < rbsp.Length; i++)
        {
            byte current = escapedPayload[i];
            if (zeros >= 2 && current == 0x03)
            {
                zeros = 0;
                continue;
            }
            rbsp[length++] = current;
            zeros = current == 0x00 ? zeros + 1 : 0;
        }

        var reader = new BitReader(rbsp.AsSpan(0, length));
        if (!reader.TryReadBits(6, out uint rpuType) || rpuType != 2) return null;
        if (!reader.TryReadBits(11, out uint rpuFormat)) return null;
        if (!reader.TryReadBits(4, out uint vdrRpuProfile)) return null;
        if (!reader.TryReadBits(4, out _)) return null; // vdr_rpu_level
        if (!reader.TryReadBit(out bool seqInfoPresent) || !seqInfoPresent) return null;

        if (!reader.TryReadBit(out _)) return null; // chroma_resampling_explicit_filter_flag
        if (!reader.TryReadBits(2, out uint coeffDataType)) return null;
        uint coeffLog2Denom = 0;
        if (coeffDataType == 0 && !reader.TryReadUe(out coeffLog2Denom)) return null;
        int coeffBits = coeffDataType switch
        {
            0 when coeffLog2Denom <= 23 => (int)coeffLog2Denom,
            1 => 32,
            _ => -1,
        };
        if (coeffBits < 0) return null;
        if (!reader.TryReadBits(2, out _)) return null; // vdr_rpu_normalized_idc
        if (!reader.TryReadBit(out _)) return null; // bl_video_full_range_flag

        if ((rpuFormat & 0x700) != 0) return null;
        if (!reader.TryReadUe(out uint blBitDepthMinus8) || blBitDepthMinus8 > 8) return null;
        if (!reader.TryReadUe(out uint rawElBitDepth)) return null;
        uint elBitDepthMinus8 = rawElBitDepth & 0xFF;
        if (elBitDepthMinus8 > 8) return null;
        if (!reader.TryReadUe(out _)) return null; // vdr_bit_depth_minus8
        if (!reader.TryReadBit(out _)) return null; // spatial_resampling_filter_flag
        if (!reader.TryReadBits(3, out _)) return null; // reserved_zero_3bits
        if (!reader.TryReadBit(out bool elSpatialResampling)) return null;
        if (!reader.TryReadBit(out bool disableResidual)) return null;

        if (!reader.TryReadBit(out _)) return null; // vdr_dm_metadata_present_flag
        if (!reader.TryReadBit(out bool usePrevVdrRpu)) return null;
        if (usePrevVdrRpu) return null; // 复用前帧参数，不含本帧 NLQ，继续检查下一个 RPU 包。

        // 严格按 dovi_tool 规范：Profile 7 双层流必须满足 profile=1、elSpatialResampling=true、disableResidual=false，
        // 再依据后续 NLQ 映射参数区分 MEL/FEL；不满足前置条件或缺少 NLQ 时一律返回 null（仅报 Profile 7）。
        if (vdrRpuProfile != 1 || !elSpatialResampling || disableResidual) return null;

        // 解析 rpu_data_mapping：跳过 3 通道重塑曲线，定位到末尾的 rpu_data_nlq。
        int blBits = (int)(blBitDepthMinus8 + 8);
        int elBits = (int)(elBitDepthMinus8 + 8);
        if (!reader.TryReadUe(out _)) return null; // vdr_rpu_id
        if (!reader.TryReadUe(out _)) return null; // mapping_color_space
        if (!reader.TryReadUe(out _)) return null; // mapping_chroma_format_idc

        Span<int> numPieces = stackalloc int[3];
        for (int cmp = 0; cmp < 3; cmp++)
        {
            if (!reader.TryReadUe(out uint pivotsMinus2) || pivotsMinus2 >= 9) return null;
            int pivotCount = (int)pivotsMinus2 + 2;
            numPieces[cmp] = (int)pivotsMinus2 + 1;
            for (int i = 0; i < pivotCount; i++)
                if (!reader.TryReadBits(blBits, out _)) return null;
        }

        // Profile 7 NLQ 头
        if (!reader.TryReadBits(3, out uint nlqMethodIdc) || nlqMethodIdc != 0) return null;
        for (int i = 0; i < 2; i++)
            if (!reader.TryReadBits(blBits, out _)) return null; // nlq_pred_pivot_value[2]

        if (!reader.TryReadUe(out _)) return null; // num_x_partitions_minus1
        if (!reader.TryReadUe(out _)) return null; // num_y_partitions_minus1

        for (int cmp = 0; cmp < 3; cmp++)
        {
            for (int piece = 0; piece < numPieces[cmp]; piece++)
            {
                if (!reader.TryReadUe(out uint mappingIdc)) return null;
                if (mappingIdc == 0)
                {
                    // MAPPING_POLYNOMIAL
                    if (!reader.TryReadUe(out uint polyOrderMinus1) || polyOrderMinus1 > 1) return null;
                    bool linearInterp = false;
                    if (polyOrderMinus1 == 0 && !reader.TryReadBit(out linearInterp)) return null;
                    if (polyOrderMinus1 == 0 && linearInterp) return null;
                    int coefCount = (int)polyOrderMinus1 + 2;
                    for (int j = 0; j < coefCount; j++)
                    {
                        if (coeffDataType == 0 && !reader.TryReadUe(out _)) return null; // se(v) 与 ue(v) 同比特数
                        if (coeffBits > 0 && !reader.TryReadBits(coeffBits, out _)) return null;
                    }
                }
                else if (mappingIdc == 1)
                {
                    // MAPPING_MMR
                    if (!reader.TryReadBits(2, out uint mmrOrderMinus1) || mmrOrderMinus1 > 2) return null;
                    if (coeffDataType == 0 && !reader.TryReadUe(out _)) return null; // mmr_constant_int
                    if (coeffBits > 0 && !reader.TryReadBits(coeffBits, out _)) return null; // mmr_constant
                    int orderCount = (int)mmrOrderMinus1 + 1;
                    for (int j = 0; j < orderCount; j++)
                    {
                        for (int k = 0; k < 7; k++)
                        {
                            if (coeffDataType == 0 && !reader.TryReadUe(out _)) return null;
                            if (coeffBits > 0 && !reader.TryReadBits(coeffBits, out _)) return null;
                        }
                    }
                }
                else
                {
                    return null;
                }
            }
        }

        // 解析 rpu_data_nlq：与 dovi_tool::RpuDataNlq::is_mel 完全一致。
        bool allMel = true;
        for (int cmp = 0; cmp < 3; cmp++)
        {
            if (!reader.TryReadBits(elBits, out uint nlqOffset)) return null;
            uint vdrInMaxInt = 0;
            if (coeffDataType == 0 && !reader.TryReadUe(out vdrInMaxInt)) return null;
            uint vdrInMax = 0;
            if (coeffBits > 0 && !reader.TryReadBits(coeffBits, out vdrInMax)) return null;

            uint slopeInt = 0, slope = 0, thresholdInt = 0, threshold = 0;
            if (coeffDataType == 0 && !reader.TryReadUe(out slopeInt)) return null;
            if (coeffBits > 0 && !reader.TryReadBits(coeffBits, out slope)) return null;
            if (coeffDataType == 0 && !reader.TryReadUe(out thresholdInt)) return null;
            if (coeffBits > 0 && !reader.TryReadBits(coeffBits, out threshold)) return null;

            if (nlqOffset != 0 || vdrInMaxInt != 1 || vdrInMax != 0
                || slopeInt != 0 || slope != 0 || thresholdInt != 0 || threshold != 0)
            {
                allMel = false;
            }
        }

        return allMel ? "MEL" : "FEL";
    }

    private static byte[] ExtractHexDumpBytes(string dump)
    {
        var output = new List<byte>(Math.Min(dump.Length / 3, 4096));
        foreach (var row in dump.AsSpan().Split('\n'))
        {
            var line = dump.AsSpan()[row];
            if (line.Length < 12 || !line[8..].StartsWith(": ", StringComparison.Ordinal)) continue;
            var payload = line[10..];
            int ascii = payload.IndexOf("  ", StringComparison.Ordinal);
            if (ascii >= 0) payload = payload[..ascii];
            for (int i = 0; i + 1 < payload.Length;)
            {
                if (payload[i] == ' ') { i++; continue; }
                int high = Hex(payload[i++]), low = Hex(payload[i++]);
                if (high < 0 || low < 0) break;
                output.Add((byte)((high << 4) | low));
            }
        }
        return output.ToArray();
    }

    private ref struct BitReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _bitOffset = 0;

        internal bool TryReadBit(out bool value)
        {
            value = false;
            if (!TryReadBits(1, out uint bit)) return false;
            value = bit != 0;
            return true;
        }

        internal bool TryReadBits(int count, out uint value)
        {
            value = 0;
            if (count <= 0 || count > 32 || _bitOffset + count > _data.Length * 8) return false;
            for (int i = 0; i < count; i++)
            {
                int byteIndex = _bitOffset >> 3;
                int shift = 7 - (_bitOffset & 7);
                value = (value << 1) | (uint)((_data[byteIndex] >> shift) & 1);
                _bitOffset++;
            }
            return true;
        }

        internal bool TryReadUe(out uint value)
        {
            value = 0;
            int leadingZeros = 0;
            while (TryReadBit(out bool bit))
            {
                if (bit) break;
                if (++leadingZeros > 31) return false;
            }
            if (leadingZeros == 0) return true;
            if (!TryReadBits(leadingZeros, out uint suffix)) return false;
            value = ((1u << leadingZeros) - 1u) + suffix;
            return true;
        }
    }

    private static int Hex(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };
}
