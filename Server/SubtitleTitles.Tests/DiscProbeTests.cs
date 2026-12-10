using System.Text;
using System.Text.Json;
using Xunit;

namespace Jellyfin.Plugin.MaftySubtitleTitles.Tests;

public sealed class DiscProbeTests
{
    [Fact]
    public void ParseRpuHeaderDistinguishesFelAndMel()
    {
        var felPayload = BuildRpuHeader(elSpatialResampling: true, disableResidual: false);
        var melPayload = BuildRpuHeader(elSpatialResampling: true, disableResidual: true);

        Assert.Equal("FEL", DiscProbe.ParseRpuHeaderEnhancementLayer(felPayload));
        Assert.Equal("MEL", DiscProbe.ParseRpuHeaderEnhancementLayer(melPayload));
    }

    [Fact]
    public void ParseEnhancementLayerHandlesHexDumpAndEmulationPreventionByte()
    {
        var felPayload = BuildRpuHeader(elSpatialResampling: true, disableResidual: false);
        // 在数据前插入 00 00 03 防竞争字节序列以验证 RBSP 去转义逻辑。
        var annexB = new List<byte> { 0x00, 0x00, 0x00, 0x01, 0x7c, 0x01, 0x19 };
        annexB.AddRange(InsertEmulationPrevention(felPayload));
        annexB.AddRange([0x00, 0x00, 0x01, 0x40, 0x01]);

        var dump = FormatFfprobeHexDump(annexB.ToArray());
        Assert.True(DiscProbe.HasRpu(dump));
        Assert.Equal("FEL", DiscProbe.ParseEnhancementLayer(dump));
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

    private static byte[] BuildRpuHeader(bool elSpatialResampling, bool disableResidual)
    {
        var bits = new BitWriter();
        bits.WriteBits(2, 6);        // rpu_type = 2
        bits.WriteBits(18, 11);      // rpu_format = 18 (0x012)
        bits.WriteBits(1, 4);        // vdr_rpu_profile = 1 (Profile 7)
        bits.WriteBits(0, 4);        // vdr_rpu_level = 0
        bits.WriteBit(true);         // vdr_seq_info_present_flag = 1
        bits.WriteBit(false);        // chroma_resampling_explicit_filter_flag = 0
        bits.WriteBits(0, 2);        // coefficient_data_type = 0 (fixed-point)
        bits.WriteUe(23);            // coefficient_log2_denom = 23
        bits.WriteBits(0, 2);        // vdr_rpu_normalized_idc = 0
        bits.WriteBit(false);        // bl_video_full_range_flag = 0
        bits.WriteUe(2);             // bl_bit_depth_minus8 = 2 (10-bit)
        bits.WriteUe(2);             // el_bit_depth_minus8 = 2 (10-bit)
        bits.WriteUe(4);             // vdr_bit_depth_minus8 = 4 (12-bit)
        bits.WriteBit(false);        // spatial_resampling_filter_flag = 0
        bits.WriteBits(0, 3);        // reserved_zero_3bits = 0
        bits.WriteBit(elSpatialResampling);
        bits.WriteBit(disableResidual);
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
