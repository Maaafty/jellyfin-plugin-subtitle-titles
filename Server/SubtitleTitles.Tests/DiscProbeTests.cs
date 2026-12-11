using System.Text;
using System.Text.Json;
using Xunit;

namespace Jellyfin.Plugin.MaftySubtitleTitles.Tests;

public sealed class DiscProbeTests
{
    [Fact]
    public void ParseRpuHeaderDistinguishesFelAndMelViaNlq()
    {
        var felPayload = BuildRpuPayload(elSpatialResampling: true, disableResidual: false, includeNlq: true, melNlq: false);
        var melViaNlqPayload = BuildRpuPayload(elSpatialResampling: true, disableResidual: false, includeNlq: true, melNlq: true);
        var residualDisabledPayload = BuildRpuPayload(elSpatialResampling: true, disableResidual: true, includeNlq: false, melNlq: false);
        var headerOnlyPayload = BuildRpuPayload(elSpatialResampling: true, disableResidual: false, includeNlq: false, melNlq: false);

        Assert.Equal("FEL", DiscProbe.ParseRpuHeaderEnhancementLayer(felPayload));
        Assert.Equal("MEL", DiscProbe.ParseRpuHeaderEnhancementLayer(melViaNlqPayload));
        // disableResidual=true 或缺少 NLQ 映射参数时，缺少 Profile 7 MEL/FEL 判定证据，绝不误标增强层类型。
        Assert.Null(DiscProbe.ParseRpuHeaderEnhancementLayer(residualDisabledPayload));
        Assert.Null(DiscProbe.ParseRpuHeaderEnhancementLayer(headerOnlyPayload));
    }

    [Fact]
    public void ParseEnhancementLayerHandlesHexDumpAndEmulationPreventionByte()
    {
        var felPayload = BuildRpuPayload(elSpatialResampling: true, disableResidual: false, includeNlq: true, melNlq: false);
        // 在数据前插入 00 00 03 防竞争字节序列以验证 RBSP 去转义逻辑。
        var annexB = new List<byte> { 0x00, 0x00, 0x00, 0x01, 0x7c, 0x01, 0x19 };
        annexB.AddRange(InsertEmulationPrevention(felPayload));
        annexB.AddRange([0x00, 0x00, 0x01, 0x40, 0x01]);

        var dump = FormatFfprobeHexDump(annexB.ToArray());
        Assert.True(DiscProbe.HasRpu(dump));
        Assert.Equal("FEL", DiscProbe.ParseEnhancementLayer(dump));
    }

    [Fact]
    public void NavigationFingerprintInvalidatesWhenBdmvStreamFilesAppear()
    {
        var root = Path.Combine(Path.GetTempPath(), "mafty-bdmv-fp-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "BDMV", "PLAYLIST"));
            Directory.CreateDirectory(Path.Combine(root, "BDMV", "STREAM"));
            File.WriteAllBytes(Path.Combine(root, "BDMV", "index.bdmv"), [1, 2, 3, 4]);
            File.WriteAllBytes(Path.Combine(root, "BDMV", "PLAYLIST", "00001.mpls"), [1, 2, 3, 4]);

            var before = DiscEditionStore.NavigationFingerprint(root);
            Assert.NotNull(before);

            File.WriteAllBytes(Path.Combine(root, "BDMV", "STREAM", "00000.m2ts"), [1, 2, 3, 4, 5, 6]);
            var after = DiscEditionStore.NavigationFingerprint(root);
            Assert.NotNull(after);
            Assert.NotEqual(before, after);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DiscProbeNlqHandlesMmrCurvePayload()
    {
        var felMmr = BuildRpuPayload(elSpatialResampling: true, disableResidual: false, includeNlq: true, melNlq: false, useMmr: true);
        var melMmr = BuildRpuPayload(elSpatialResampling: true, disableResidual: false, includeNlq: true, melNlq: true, useMmr: true);
        Assert.Equal("FEL", DiscProbe.ParseRpuHeaderEnhancementLayer(felMmr));
        Assert.Equal("MEL", DiscProbe.ParseRpuHeaderEnhancementLayer(melMmr));
    }

    [Fact]
    public void ParseEnhancementLayerReturnsNullForNonRpuOrTruncatedData()
    {
        Assert.Null(DiscProbe.ParseRpuHeaderEnhancementLayer([]));
        Assert.Null(DiscProbe.ParseRpuHeaderEnhancementLayer([0x00, 0x00]));
        Assert.Null(DiscProbe.ParseEnhancementLayerFromAnnexB([0x00, 0x00, 0x01, 0x7c, 0x01, 0x19, 0xFF]));
    }

    [Fact]
    public void ClassifyStreamsMarksStandard1080pBluRayAsNoEnhancementLayer()
    {
        using var h264Doc = JsonDocument.Parse("""[{"id":"0x1011","codec_name":"h264"}]""");
        var h264 = DiscProbe.ClassifyStreams(h264Doc.RootElement, 1);
        Assert.NotNull(h264);
        Assert.Equal("no-enhancement-layer", h264!.Status);
        Assert.Equal(1, h264.VerifiedPlaylist);

        using var hevcOnlyDoc = JsonDocument.Parse("""[{"id":"0x1011","codec_name":"hevc"}]""");
        var hevcOnly = DiscProbe.ClassifyStreams(hevcOnlyDoc.RootElement, 7);
        Assert.NotNull(hevcOnly);
        Assert.Equal("no-enhancement-layer", hevcOnly!.Status);

        using var dvCandidateDoc = JsonDocument.Parse("""[{"id":"0x1011","codec_name":"hevc"},{"id":"0x1015","codec_name":"hevc"}]""");
        Assert.Null(DiscProbe.ClassifyStreams(dvCandidateDoc.RootElement, 800));

        using var emptyDoc = JsonDocument.Parse("""[]""");
        Assert.Equal("unknown", DiscProbe.ClassifyStreams(emptyDoc.RootElement, 1)!.Status);
    }

    private static byte[] BuildRpuPayload(bool elSpatialResampling, bool disableResidual, bool includeNlq, bool melNlq, bool useMmr = false)
    {
        const int coeffBits = 23;
        var bits = new BitWriter();
        bits.WriteBits(2, 6);        // rpu_type = 2
        bits.WriteBits(18, 11);      // rpu_format = 18 (0x012)
        bits.WriteBits(1, 4);        // vdr_rpu_profile = 1 (Profile 7)
        bits.WriteBits(0, 4);        // vdr_rpu_level = 0
        bits.WriteBit(true);         // vdr_seq_info_present_flag = 1
        bits.WriteBit(false);        // chroma_resampling_explicit_filter_flag = 0
        bits.WriteBits(0, 2);        // coefficient_data_type = 0 (fixed-point)
        bits.WriteUe(coeffBits);     // coefficient_log2_denom = 23
        bits.WriteBits(0, 2);        // vdr_rpu_normalized_idc = 0
        bits.WriteBit(false);        // bl_video_full_range_flag = 0
        bits.WriteUe(2);             // bl_bit_depth_minus8 = 2 (10-bit)
        bits.WriteUe(2);             // el_bit_depth_minus8 = 2 (10-bit)
        bits.WriteUe(4);             // vdr_bit_depth_minus8 = 4 (12-bit)
        bits.WriteBit(false);        // spatial_resampling_filter_flag = 0
        bits.WriteBits(0, 3);        // reserved_zero_3bits = 0
        bits.WriteBit(elSpatialResampling);
        bits.WriteBit(disableResidual);
        bits.WriteBit(false);        // vdr_dm_metadata_present_flag = 0
        bits.WriteBit(false);        // use_prev_vdr_rpu_flag = 0

        if (includeNlq && !disableResidual)
        {
            bits.WriteUe(0);         // vdr_rpu_id
            bits.WriteUe(0);         // mapping_color_space
            bits.WriteUe(0);         // mapping_chroma_format_idc
            for (int cmp = 0; cmp < 3; cmp++)
            {
                bits.WriteUe(0);         // num_pivots_minus2 = 0 (2 pivots, 1 piece)
                bits.WriteBits(0, 10);
                bits.WriteBits(1023, 10);
            }
            bits.WriteBits(0, 3);    // nlq_method_idc = 0 (LinearDeadzone)
            bits.WriteBits(0, 10);   // nlq_pred_pivot_value[0]
            bits.WriteBits(1023, 10);// nlq_pred_pivot_value[1]
            bits.WriteUe(0);         // num_x_partitions_minus1
            bits.WriteUe(0);         // num_y_partitions_minus1

            for (int cmp = 0; cmp < 3; cmp++)
            {
                if (useMmr && cmp > 0)
                {
                    bits.WriteUe(1); // mapping_idc = 1 (MMR)
                    bits.WriteBits(0, 2); // mmr_order_minus1 = 0 (1 order)
                    bits.WriteUe(0); // mmr_constant_int
                    bits.WriteBits(0, coeffBits);
                    for (int k = 0; k < 7; k++)
                    {
                        bits.WriteUe(0);
                        bits.WriteBits(0, coeffBits);
                    }
                }
                else
                {
                    bits.WriteUe(0);     // mapping_idc = 0 (Polynomial)
                    bits.WriteUe(0);     // poly_order_minus1 = 0 (2 coefs)
                    bits.WriteBit(false);// linear_interp_flag = 0
                    for (int j = 0; j < 2; j++)
                    {
                        bits.WriteUe(0); // poly_coef_int
                        bits.WriteBits(0, coeffBits);
                    }
                }
            }

            // rpu_data_nlq
            for (int cmp = 0; cmp < 3; cmp++)
            {
                bits.WriteBits(melNlq ? 0u : 512u, 10); // nlq_offset
                bits.WriteUe(1);                        // vdr_in_max_int
                bits.WriteBits(0, coeffBits);           // vdr_in_max
                bits.WriteUe(melNlq ? 0u : 1u);         // linear_deadzone_slope_int
                bits.WriteBits(0, coeffBits);           // linear_deadzone_slope
                bits.WriteUe(0);                        // linear_deadzone_threshold_int
                bits.WriteBits(0, coeffBits);           // linear_deadzone_threshold
            }
        }

        bits.WriteBits(0, 8);        // 补足尾部字节
        return bits.ToBytes();
    }

    private static byte[] InsertEmulationPrevention(byte[] rbsp)
    {
        var output = new List<byte>(rbsp.Length + 4);
        int zeros = 0;
        foreach (byte b in rbsp)
        {
            if (zeros == 2 && b <= 0x03)
            {
                output.Add(0x03);
                zeros = 0;
            }
            output.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return output.ToArray();
    }

    private static string FormatFfprobeHexDump(byte[] bytes)
    {
        var sb = new StringBuilder();
        for (int offset = 0; offset < bytes.Length; offset += 16)
        {
            sb.Append($"{offset:x8}: ");
            int count = Math.Min(16, bytes.Length - offset);
            for (int i = 0; i < count; i++)
            {
                sb.Append($"{bytes[offset + i]:x2}");
                if (i % 2 == 1) sb.Append(' ');
            }
            sb.Append("  ................\n");
        }
        return sb.ToString();
    }

    private sealed class BitWriter
    {
        private readonly List<bool> _bits = [];

        public void WriteBit(bool value) => _bits.Add(value);

        public void WriteBits(uint value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
                _bits.Add(((value >> i) & 1) != 0);
        }

        public void WriteUe(uint value)
        {
            uint codeNum = value + 1;
            int bitLength = 0;
            for (uint t = codeNum; t > 0; t >>= 1) bitLength++;
            int leadingZeros = bitLength - 1;
            for (int i = 0; i < leadingZeros; i++) WriteBit(false);
            WriteBits(codeNum, bitLength);
        }

        public byte[] ToBytes()
        {
            int byteCount = (_bits.Count + 7) / 8;
            var result = new byte[byteCount];
            for (int i = 0; i < _bits.Count; i++)
                if (_bits[i]) result[i >> 3] |= (byte)(1 << (7 - (i & 7)));
            return result;
        }
    }
}
