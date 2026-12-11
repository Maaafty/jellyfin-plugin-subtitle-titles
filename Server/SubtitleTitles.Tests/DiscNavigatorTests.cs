using System.Buffers.Binary;
using System.Text;
using Xunit;

namespace Jellyfin.Plugin.MaftySubtitleTitles.Tests;

[Collection("ScanProgressHub")]
public sealed class DiscNavigatorTests
{
    [Fact]
    public void ReadParsesStnAudioSubtitlesChaptersAndAuthoredMetadata()
    {
        var mpls = BuildMinimalMpls(
            clipName: "00001",
            inTime: 45_000 * 10,
            outTime: 45_000 * (10 + 7200),
            chapterTimes: [45_000 * 10, 45_000 * 1810, 45_000 * 3610],
            audioEntries: [(0x83, 12, "eng"), (0x86, 6, "jpn")],
            subtitleLanguages: ["eng", "zho", "jpn"]);

        var xml = Encoding.UTF8.GetBytes(
            """<playlist-metadata><playlist id="00800" name="Feature_Extended" /></playlist-metadata>""");

        using var volume = new MemoryDiscVolume(new Dictionary<string, byte[]>
        {
            ["BDMV/STREAM/00001.m2ts"] = [0x47],
            ["BDMV/PLAYLIST/00800.mpls"] = mpls,
            ["BDMV/JAR/00001/playlists.xml"] = xml,
        });

        var editions = DiscNavigator.Read(volume, CancellationToken.None);
        var edition = Assert.Single(editions);
        Assert.Equal("00800.mpls", edition.Playlist);
        Assert.Equal("Feature_Extended", edition.Name);
        Assert.Equal("authored", edition.Evidence);
        Assert.Equal(7200, edition.DurationSeconds, precision: 3);
        Assert.Equal(3, edition.Chapters);

        Assert.Equal(2, edition.AudioTracks.Length);
        Assert.Equal(new DiscNavigator.AudioTrack("TrueHD", "7.1", "eng", 0x1100), edition.AudioTracks[0]);
        Assert.Equal(new DiscNavigator.AudioTrack("DTS-HD MA", "5.1", "jpn", 0x1101), edition.AudioTracks[1]);
        Assert.Equal(["eng", "zho", "jpn"], edition.SubtitleLanguages);
        Assert.NotNull(edition.SubtitlePids);
        Assert.Equal([0x1200, 0x1201, 0x1202], edition.SubtitlePids!);
    }

    [Fact]
    public async Task DiscEditionStoreCachesNavigationAndMigratesLegacyProbeJson()
    {
        var tempDir = Directory.CreateTempSubdirectory("mafty-disc-test-");
        try
        {
            var discRoot = Path.Combine(tempDir.FullName, "MovieBDMV");
            Directory.CreateDirectory(Path.Combine(discRoot, "BDMV", "PLAYLIST"));
            Directory.CreateDirectory(Path.Combine(discRoot, "BDMV", "STREAM"));
            Directory.CreateDirectory(Path.Combine(discRoot, "BDMV", "JAR", "00001"));

            var mpls = BuildMinimalMpls(
                clipName: "00001",
                inTime: 45_000,
                outTime: 45_000 * 3601,
                chapterTimes: [45_000, 45_000 * 1801],
                audioEntries: [(0x83, 12, "eng")],
                subtitleLanguages: ["zho"]);
            await File.WriteAllBytesAsync(Path.Combine(discRoot, "BDMV", "PLAYLIST", "00800.mpls"), mpls);
            await File.WriteAllBytesAsync(Path.Combine(discRoot, "BDMV", "STREAM", "00001.m2ts"), new byte[128]);
            await File.WriteAllTextAsync(Path.Combine(discRoot, "BDMV", "JAR", "00001", "playlists.xml"),
                """<playlist-metadata><playlist id="00800" name="Feature" /></playlist-metadata>""");

            var dataPath = Path.Combine(tempDir.FullName, "data");
            var store = new DiscEditionStore(dataPath);
            var id = Guid.NewGuid();

            // 预写入旧版缓存格式（顶层直接是 Dictionary<string, Probe>），验证兼容读取不报错。
            var cacheDir = Path.Combine(dataPath, "mafty-disc-editions-v1");
            Directory.CreateDirectory(cacheDir);
            var cacheFile = Path.Combine(cacheDir, id.ToString("N") + ".json");
            await File.WriteAllTextAsync(cacheFile, """{"00800.mpls":{"Fingerprint":"stale","Result":{"Status":"confirmed","Profile":7}}}""");

            // 第一次调用解析并落盘新版导航缓存
            var first = await store.Describe(discRoot, id, CancellationToken.None);
            var firstEdition = Assert.Single(first.Editions);
            Assert.Equal("00800.mpls", firstEdition.Playlist);
            Assert.Equal("authored", firstEdition.Evidence);
            Assert.Equal(2, firstEdition.Chapters);
            Assert.Equal("not-scanned", firstEdition.Status);
            Assert.Single(firstEdition.AudioTracks!);
            Assert.Equal(["zho"], firstEdition.SubtitleLanguages!);

            // 验证缓存文件已生成且再次 Describe 可直接命中缓存
            Assert.True(File.Exists(cacheFile));
            var second = await store.Describe(discRoot, id, CancellationToken.None);
            Assert.Single(second.Editions);
            Assert.Equal("00800.mpls", second.Editions[0].Playlist);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SamePathDiscSwapInvalidatesSubtitleAndDiscCachesEvenWithIdenticalPlaylistAndStreams()
    {
        var tempDir = Directory.CreateTempSubdirectory("mafty-disc-swap-test-");
        try
        {
            var discRoot = Path.Combine(tempDir.FullName, "MovieBDMV");
            var dataPath = Path.Combine(tempDir.FullName, "data");
            var discStateFolder = Path.Combine(dataPath, DiscEditionStore.StateDirectory);
            var store = new DiscEditionStore(dataPath);
            var id = Guid.NewGuid();

            void WriteDisc(string mplsName, int streamBytes, DateTime mtimeUtc)
            {
                if (Directory.Exists(discRoot)) Directory.Delete(discRoot, recursive: true);
                Directory.CreateDirectory(Path.Combine(discRoot, "BDMV", "PLAYLIST"));
                Directory.CreateDirectory(Path.Combine(discRoot, "BDMV", "STREAM"));
                Directory.CreateDirectory(Path.Combine(discRoot, "BDMV", "JAR", "00001"));

                var mpls = BuildMinimalMpls(
                    clipName: "00001",
                    inTime: 45_000,
                    outTime: 45_000 * 3601,
                    chapterTimes: [45_000, 45_000 * 1801],
                    audioEntries: [(0x83, 12, "eng")],
                    subtitleLanguages: ["zho"]);
                var mplsPath = Path.Combine(discRoot, "BDMV", "PLAYLIST", "00800.mpls");
                var m2tsPath = Path.Combine(discRoot, "BDMV", "STREAM", "00001.m2ts");
                var xmlPath = Path.Combine(discRoot, "BDMV", "JAR", "00001", "playlists.xml");
                File.WriteAllBytes(mplsPath, mpls);
                File.WriteAllBytes(m2tsPath, new byte[streamBytes]);
                File.WriteAllText(xmlPath, $"""<playlist-metadata><playlist id="00800" name="{mplsName}" /></playlist-metadata>""");
                File.SetLastWriteTimeUtc(mplsPath, mtimeUtc);
                File.SetLastWriteTimeUtc(m2tsPath, mtimeUtc);
                File.SetLastWriteTimeUtc(xmlPath, mtimeUtc);
            }

            // 1. 从空缓存先扫 A 盘（含 00800.mpls，确认 DV P7 FEL）
            WriteDisc("Feature_DiscA", streamBytes: 256, mtimeUtc: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            int probeCalls = 0;
            await store.Scan(
                discRoot,
                id,
                (_, _, _, _) => { },
                (_, _, _) =>
                {
                    probeCalls++;
                    return Task.FromResult(new DiscProbe.Result("confirmed", Profile: 7, EnhancementLayer: "FEL"));
                },
                CancellationToken.None);
            Assert.Equal(1, probeCalls);

            // 未换盘时，光盘探测缓存与详情/总览均继续命中 A 盘结果，不触发重复探测。
            await store.Scan(
                discRoot,
                id,
                (_, _, _, _) => { },
                (_, _, _) =>
                {
                    probeCalls++;
                    return Task.FromResult(new DiscProbe.Result("no-enhancement-layer"));
                },
                CancellationToken.None);
            Assert.Equal(1, probeCalls);

            var discADetail = await store.Describe(discRoot, id, CancellationToken.None);
            Assert.Equal("confirmed", Assert.Single(discADetail.Editions).Status);
            Assert.Equal(7, discADetail.Editions[0].DolbyVisionProfile);
            var discCacheFile = Path.Combine(discStateFolder, id.ToString("N") + ".json");
            var discAOverview = DiscEditionStore.SummarizeForSource(discCacheFile, discRoot);
            Assert.True(discAOverview.HasResult);
            Assert.Equal("dv", discAOverview.State);
            Assert.Equal("DV P7 FEL", discAOverview.DolbyVisionLabel);

            // A 盘字幕缓存（含 MediaStamp）未换盘时，读取与跳重扫均命中；缺失 MediaStamp 时均失效。
            (int Index, string? Codec)[] sameStreams = [(4, "pgssub")];
            var stampA = Recognition.FormatDiscMediaStamp(discRoot);
            Assert.False(string.IsNullOrEmpty(stampA));
            Assert.True(Recognition.IsDiscSubtitleCacheValid("fp-disc-a", stampA, sameStreams, [], discRoot, sameStreams));
            Assert.True(Recognition.CanReuseDiscSubtitleCache("fp-disc-a", stampA, "fp-disc-a", discRoot));

            Assert.False(Recognition.IsDiscSubtitleCacheValid("fp-disc-a", null, sameStreams, [], discRoot, sameStreams));
            Assert.False(Recognition.CanReuseDiscSubtitleCache("fp-disc-a", null, "fp-disc-a", discRoot));

            // 2. 同路径换成 B 盘：仍含同名 00800.mpls，字幕流 Index=4/pgssub 也完全相同。
            WriteDisc("Feature_DiscB", streamBytes: 512, mtimeUtc: new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));

            // 字幕缓存读取和跳重扫均判失效，不得把 A 盘字幕标题串给 B 盘。
            Assert.False(Recognition.IsDiscSubtitleCacheValid("fp-disc-a", stampA, sameStreams, [], discRoot, sameStreams));
            Assert.False(Recognition.CanReuseDiscSubtitleCache("fp-disc-a", stampA, "fp-disc-a", discRoot));

            // 光盘探测未重扫前：管理总览显示未探测（pending），不得继承 A 盘 DV，也不误报无 DV。
            var discBOverviewBeforeDescribe = DiscEditionStore.SummarizeForSource(discCacheFile, discRoot);
            Assert.False(discBOverviewBeforeDescribe.HasResult);
            Assert.Equal("pending", discBOverviewBeforeDescribe.State);
            Assert.Null(discBOverviewBeforeDescribe.DolbyVisionLabel);

            // 打开详情页调用 Describe() 刷新目录并落盘：详情显示 not-scanned 且无 DV，管理总览仍显示未探测（pending）。
            var discBDetail = await store.Describe(discRoot, id, CancellationToken.None);
            var discBEdition = Assert.Single(discBDetail.Editions);
            Assert.Equal("00800.mpls", discBEdition.Playlist);
            Assert.Equal("Feature_DiscB", discBEdition.Name);
            Assert.Equal("not-scanned", discBEdition.Status);
            Assert.Null(discBEdition.DolbyVisionProfile);
            Assert.Null(discBEdition.EnhancementLayer);

            var discBOverviewAfterDescribe = DiscEditionStore.SummarizeForSource(discCacheFile, discRoot);
            Assert.False(discBOverviewAfterDescribe.HasResult);
            Assert.Equal("pending", discBOverviewAfterDescribe.State);
            Assert.Null(discBOverviewAfterDescribe.DolbyVisionLabel);

            // 3. 重新探测 B 盘（无 DV 增强层）后，未换盘时新缓存稳定命中。
            await store.Scan(
                discRoot,
                id,
                (_, _, _, _) => { },
                (_, _, _) =>
                {
                    probeCalls++;
                    return Task.FromResult(new DiscProbe.Result("no-enhancement-layer"));
                },
                CancellationToken.None);
            Assert.Equal(2, probeCalls);

            var discBOverviewAfterScan = DiscEditionStore.SummarizeForSource(discCacheFile, discRoot);
            Assert.True(discBOverviewAfterScan.HasResult);
            Assert.Equal("no-dv", discBOverviewAfterScan.State);
            Assert.Null(discBOverviewAfterScan.DolbyVisionLabel);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void DiscNavigatorSkipsSilentLeadingLogoPlayItemAndUsesFeatureStnTable()
    {
        // 首个 PlayItem 为 3 秒无音轨/无字幕版权 Logo，第 2 个 PlayItem 才是正片（含 TrueHD 音轨与中英双 PGS）。
        var silentIntro = BuildPlayItem("00000", inTime: 0, outTime: 3 * 45_000, [], []);
        var mainFeature = BuildPlayItem(
            "00001",
            inTime: 0,
            outTime: 5400 * 45_000,
            [(0x83, 6, "eng")],
            ["zho", "eng"]);

        var playlistSection = new List<byte> { 0x00, 0x00 };
        WriteU16(playlistSection, 2);
        WriteU16(playlistSection, 0);
        WriteU16(playlistSection, (ushort)silentIntro.Count);
        playlistSection.AddRange(silentIntro);
        WriteU16(playlistSection, (ushort)mainFeature.Count);
        playlistSection.AddRange(mainFeature);

        var marksSection = new List<byte>();
        WriteU16(marksSection, 1);
        marksSection.Add(0x00);
        marksSection.Add(0x01);
        WriteU16(marksSection, 1);
        WriteU32(marksSection, 0);
        WriteU16(marksSection, 0xFFFF);
        WriteU32(marksSection, 0);

        uint listAddress = 40;
        uint markAddress = listAddress + 4 + (uint)playlistSection.Count;
        var mpls = new List<byte>();
        mpls.AddRange("MPLS0300"u8.ToArray());
        WriteU32(mpls, listAddress);
        WriteU32(mpls, markAddress);
        WriteU32(mpls, 0);
        mpls.AddRange(new byte[20]);
        WriteU32(mpls, (uint)playlistSection.Count);
        mpls.AddRange(playlistSection);
        WriteU32(mpls, (uint)marksSection.Count);
        mpls.AddRange(marksSection);

        var volume = new MemoryDiscVolume(new Dictionary<string, byte[]>
        {
            ["BDMV/PLAYLIST/00800.mpls"] = mpls.ToArray(),
            ["BDMV/STREAM/00000.m2ts"] = new byte[192],
            ["BDMV/STREAM/00001.m2ts"] = new byte[192],
        });

        var editions = DiscNavigator.Read(volume, CancellationToken.None);
        var edition = Assert.Single(editions);
        Assert.Equal("00800.mpls", edition.Playlist);
        Assert.Single(edition.AudioTracks!);
        Assert.Equal("eng", edition.AudioTracks![0].Language);
        Assert.Equal(["zho", "eng"], edition.SubtitleLanguages!);
        Assert.Equal([0x1200, 0x1201], edition.SubtitlePids!);
    }


    private static List<byte> BuildPlayItem(
        string clipName,
        uint inTime,
        uint outTime,
        (byte Codec, int Channels, string Lang)[] audioEntries,
        string[] subtitleLanguages)
    {
        var stnBody = new List<byte>
        {
            0x00, 0x00,
            1,
            (byte)audioEntries.Length,
            (byte)subtitleLanguages.Length,
            0, 0, 0, 0, 0,
            0, 0, 0, 0
        };
        AppendStnStream(stnBody, [0x01, 0x10, 0x11], [0x24, 0x00, 0x00]);
        for (int i = 0; i < audioEntries.Length; i++)
        {
            var (codec, channels, lang) = audioEntries[i];
            byte channelByte = (byte)((channels << 4) | 0x01);
            AppendStnStream(stnBody, [0x01, 0x11, (byte)i],
                [codec, channelByte, (byte)lang[0], (byte)lang[1], (byte)lang[2]]);
        }
        for (int i = 0; i < subtitleLanguages.Length; i++)
        {
            var lang = subtitleLanguages[i];
            AppendStnStream(stnBody, [0x01, 0x12, (byte)i],
                [0x90, (byte)lang[0], (byte)lang[1], (byte)lang[2]]);
        }
        var playItem = new List<byte>();
        playItem.AddRange(Encoding.ASCII.GetBytes(clipName));
        playItem.AddRange("M2TS"u8.ToArray());
        playItem.AddRange([0x00, 0x00, 0x00]);
        WriteU32(playItem, inTime);
        WriteU32(playItem, outTime);
        playItem.AddRange(new byte[12]);
        WriteU16(playItem, (ushort)stnBody.Count);
        playItem.AddRange(stnBody);
        return playItem;
    }

    private static byte[] BuildMinimalMpls(
        string clipName,
        uint inTime,
        uint outTime,
        uint[] chapterTimes,
        (byte Codec, int Channels, string Lang)[] audioEntries,
        string[] subtitleLanguages)
    {
        var stnBody = new List<byte>
        {
            0x00, 0x00,
            1,                           // num_primary_video
            (byte)audioEntries.Length,   // num_primary_audio
            (byte)subtitleLanguages.Length, // num_pg
            0, 0, 0, 0, 0,
            0, 0, 0, 0
        };

        // 1 条主视频流 (HEVC)
        AppendStnStream(stnBody, [0x01, 0x10, 0x11], [0x24, 0x00, 0x00]);
        for (int i = 0; i < audioEntries.Length; i++)
        {
            var (codec, channels, lang) = audioEntries[i];
            byte channelByte = (byte)((channels << 4) | 0x01);
            AppendStnStream(stnBody, [0x01, 0x11, (byte)i],
                [codec, channelByte, (byte)lang[0], (byte)lang[1], (byte)lang[2]]);
        }
        for (int i = 0; i < subtitleLanguages.Length; i++)
        {
            var lang = subtitleLanguages[i];
            AppendStnStream(stnBody, [0x01, 0x12, (byte)i],
                [0x90, (byte)lang[0], (byte)lang[1], (byte)lang[2]]);
        }

        // 组装单个 PlayItem（32 字节固定头 + 2 字节 STN 长度 + STN 内容）
        var playItem = new List<byte>();
        playItem.AddRange(Encoding.ASCII.GetBytes(clipName));
        playItem.AddRange("M2TS"u8.ToArray());
        playItem.AddRange([0x00, 0x00, 0x00]); // reserved + flags + stc_id
        WriteU32(playItem, inTime);
        WriteU32(playItem, outTime);
        playItem.AddRange(new byte[12]);       // UO_mask(8) + flags(1) + still_mode(1) + still_time(2)
        WriteU16(playItem, (ushort)stnBody.Count);
        playItem.AddRange(stnBody);

        // PlayList section: 2B reserved + 2B playitem_count + 2B subpath_count + playitem record
        var playlistSection = new List<byte> { 0x00, 0x00 };
        WriteU16(playlistSection, 1);
        WriteU16(playlistSection, 0);
        WriteU16(playlistSection, (ushort)playItem.Count);
        playlistSection.AddRange(playItem);

        // PlayListMark section: 2B count + count * 14B
        var marksSection = new List<byte>();
        WriteU16(marksSection, (ushort)chapterTimes.Length);
        foreach (uint time in chapterTimes)
        {
            marksSection.Add(0x00);
            marksSection.Add(0x01); // entry-mark (chapter)
            WriteU16(marksSection, 0); // ref_to_PlayItem_id
            WriteU32(marksSection, time);
            WriteU16(marksSection, 0xFFFF);
            WriteU32(marksSection, 0);
        }

        uint listAddress = 40;
        uint markAddress = listAddress + 4 + (uint)playlistSection.Count;

        var mpls = new List<byte>();
        mpls.AddRange("MPLS0300"u8.ToArray());
        WriteU32(mpls, listAddress);
        WriteU32(mpls, markAddress);
        WriteU32(mpls, 0); // extension_data_start_address
        mpls.AddRange(new byte[20]); // 补足到偏移 40
        WriteU32(mpls, (uint)playlistSection.Count);
        mpls.AddRange(playlistSection);
        WriteU32(mpls, (uint)marksSection.Count);
        mpls.AddRange(marksSection);
        return mpls.ToArray();
    }

    private static void AppendStnStream(List<byte> target, byte[] entry, byte[] attributes)
    {
        target.Add((byte)entry.Length);
        target.AddRange(entry);
        target.Add((byte)attributes.Length);
        target.AddRange(attributes);
    }

    private static void WriteU16(List<byte> target, ushort value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buf, value);
        target.AddRange(buf.ToArray());
    }

    private static void WriteU32(List<byte> target, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, value);
        target.AddRange(buf.ToArray());
    }

    private sealed class MemoryDiscVolume(Dictionary<string, byte[]> files) : DiscVolume
    {
        internal override string[] List(string directory)
        {
            var prefix = directory.TrimEnd('/') + "/";
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in files.Keys)
            {
                if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var rest = key[prefix.Length..];
                int slash = rest.IndexOf('/');
                names.Add(slash < 0 ? rest : rest[..slash]);
            }
            return names.ToArray();
        }

        internal override Stream? Open(string path) =>
            files.TryGetValue(path, out var data) ? new MemoryStream(data, writable: false) : null;

        public override void Dispose() { }
    }
}
