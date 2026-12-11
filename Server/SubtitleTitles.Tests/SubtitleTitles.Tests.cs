using System.Runtime.InteropServices;
using Xunit;

namespace Jellyfin.Plugin.MaftySubtitleTitles.Tests;

[Collection("ScanProgressHub")]
public sealed class SubtitleRulesTests
{
    [Fact]
    public void TitleRulesFormatsCleanLanguageNamesFromDetectionOnly()
    {
        Assert.Null(TitleRules.FormatTitle(Language.Unknown, ""));
        Assert.Equal("简体中文", TitleRules.FormatTitle(Language.Simplified, "zh"));
        Assert.Equal("繁体中文", TitleRules.FormatTitle(Language.Traditional, "zh"));
        Assert.Equal("中文", TitleRules.FormatTitle(Language.Chinese, "zh"));
        Assert.Equal("简英双语", TitleRules.FormatTitle(Language.Simplified, "zh,en"));
        Assert.Equal("繁英双语", TitleRules.FormatTitle(Language.Traditional, "zh,en"));
        Assert.Equal("简日双语", TitleRules.FormatTitle(Language.Simplified, "zh,ja"));
        Assert.Equal("繁日双语", TitleRules.FormatTitle(Language.Traditional, "zh,ja"));
        Assert.Equal("中英双语", TitleRules.FormatTitle(Language.Chinese, "zh,en"));
        Assert.Equal("中日双语", TitleRules.FormatTitle(Language.Chinese, "zh,ja"));
        Assert.Equal("英语", TitleRules.FormatTitle(Language.Unknown, "en"));
        Assert.Equal("日语", TitleRules.FormatTitle(Language.Unknown, "ja"));
        Assert.Equal("瑞典语", TitleRules.FormatTitle(Language.Unknown, "sv"));
        Assert.Equal("土耳其语", TitleRules.FormatTitle(Language.Unknown, "tr"));
        Assert.Equal("简体中文 / 英语 / 日语", TitleRules.FormatTitle(Language.Simplified, "ja,zh,en"));
        // 兼容历史缓存仅有旧枚举、无 Languages 字段的记录。
        Assert.Equal("简英双语", TitleRules.FormatTitle(Language.SimplifiedEnglish, null));
    }

    [Fact]
    public void RecognitionClassifiesAssEffectsAcrossTimeline()
    {
        var lines = new List<string>
        {
            "[Events]",
            "Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text"
        };
        // 构造分布在前中后三段、共 15 个不同开始时刻的移动特效对白，应判定为 Full。
        for (int i = 0; i < 15; i++)
        {
            int sec = i * 4;
            lines.Add($"Dialogue: 0,0:00:{sec:D2}.00,0:00:{sec + 2:D2}.00,Default,,0,0,0,,{{\\move(10,20,30,40)}}Line {i}");
        }

        var (cues, effects) = Recognition.Ass(lines);
        Assert.Equal(15, cues.Count);
        Assert.Equal(AssEffects.Full, effects);
    }

    [Fact]
    public void RecognitionAssDetectsOpKaraokeAndStyledSignsWithoutMarkingPlainFade()
    {
        // 场景1：仅在片头 OP 出现的 8 句卡拉 OK 特效 + 大量普通对白，应判为 Full
        var opKaraoke = new List<string> { "[Events]", "Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text" };
        for (int i = 0; i < 8; i++)
            opKaraoke.Add($"Dialogue: 0,0:00:{i * 3:D2}.00,0:00:{i * 3 + 2:D2}.00,OP,,0,0,0,,{{\\k40}}Op{{\\k30}}Line {i}");
        for (int i = 0; i < 80; i++)
            opKaraoke.Add($"Dialogue: 0,0:{i / 60 + 2:D2}:{i % 60:D2}.00,0:{i / 60 + 2:D2}:{i % 60 + 1:D2}.00,Default,,0,0,0,,Normal dialogue {i}");
        Assert.Equal(AssEffects.Full, Recognition.Ass(opKaraoke).Effects);

        // 场景2：6 处带定位与旋转/裁剪的屏幕排版字，应判为 Full
        var signs = new List<string> { "[Events]", "Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text" };
        for (int i = 0; i < 6; i++)
            signs.Add($"Dialogue: 0,0:0{i}:10.00,0:0{i}:14.00,Sign,,0,0,0,,{{\\pos(420,180)\\frz-12}}Station {i}");
        Assert.Equal(AssEffects.Full, Recognition.Ass(signs).Effects);

        // 场景3：仅有普通淡入淡出 \fad，不应误判为 Full
        var plainFade = new List<string> { "[Events]", "Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text" };
        for (int i = 0; i < 20; i++)
            plainFade.Add($"Dialogue: 0,0:00:{i * 2:D2}.00,0:00:{i * 2 + 1:D2}.00,Default,,0,0,0,,{{\\fad(100,100)}}Dialogue {i}");
        Assert.Equal(AssEffects.Limited, Recognition.Ass(plainFade).Effects);
    }

    [Fact]
    public void TitleRulesDisambiguateStripsSharedTokensAtAnyPositionAndKeepsUniqueTracksClean()
    {
        // 不撞名：完全保持纯语言名，不附加原标题
        var unique = TitleRules.Disambiguate([
            (1, "简体中文", "中文(简)-[澄空学园][正式版]"),
            (2, "英语", "English (SDH)"),
        ]);
        Assert.Equal("简体中文", unique[1]);
        Assert.Equal("英语", unique[2]);

        // 进击的巨人：前后缀均有公共块（中文、繁、正式版）
        var aot = TitleRules.Disambiguate([
            (2, "繁体中文", "中文(繁)-[動漫國字幕組×惡魔島字幕組][正式版]"),
            (3, "繁体中文", "中文(繁)-[华盟字幕社][正式版]"),
        ]);
        Assert.Equal("繁体中文 · 動漫國字幕組×惡魔島字幕組", aot[2]);
        Assert.Equal("繁体中文 · 华盟字幕社", aot[3]);

        // 闻香识女人：公共前缀 TX-CHS + 括号内保留连字符
        var scent = TitleRules.Disambiguate([
            (6, "简体中文", "TX-CHS[GP-CCTV]"),
            (8, "简体中文", "TX-CHS[GP-ZLHN]"),
        ]);
        Assert.Equal("简体中文 · GP-CCTV", scent[6]);
        Assert.Equal("简体中文 · GP-ZLHN", scent[8]);

        // 重复块在中间
        var middle = TitleRules.Disambiguate([
            (1, "简体中文", "[澄空学园] 简体中文 校对版"),
            (2, "简体中文", "[漫游字幕组] 简体中文 正式版"),
        ]);
        Assert.Equal("简体中文 · 澄空学园 · 校对版", middle[1]);
        Assert.Equal("简体中文 · 漫游字幕组 · 正式版", middle[2]);

        // 标签顺序完全打乱
        var reordered = TitleRules.Disambiguate([
            (1, "简体中文", "[A组][简体][正式版]"),
            (2, "简体中文", "[正式版][B组][简体]"),
        ]);
        Assert.Equal("简体中文 · A组", reordered[1]);
        Assert.Equal("简体中文 · B组", reordered[2]);

        // 无公共块（台对 / TVB粤对 / 日对）
        var nexus = TitleRules.Disambiguate([
            (6, "简体中文", "台对"),
            (8, "简体中文", "TVB粤对"),
            (9, "简体中文", "日对"),
        ]);
        Assert.Equal("简体中文 · 台对", nexus[6]);
        Assert.Equal("简体中文 · TVB粤对", nexus[8]);
        Assert.Equal("简体中文 · 日对", nexus[9]);

        // 原标题全空或无有效区分：服务端直接按轨序补齐「· 版本 1 / · 版本 2」，确保插件抽屉与客户端展示最终唯一标题
        var empty = TitleRules.Disambiguate([
            (3, "繁体中文", null),
            (5, "繁体中文", ""),
        ]);
        Assert.Equal("繁体中文 · 版本 1", empty[3]);
        Assert.Equal("繁体中文 · 版本 2", empty[5]);
    }

    [Fact]
    public void BundledToolsParseBitmapRecognizesEffectsMarkerAlongsideOcrBlocks()
    {
        const string output = "0\n98\t你好世界\n\f2\n95\tHello World\n\f#effects:full\f";
        var parsed = BundledTools.ParseBitmap(output);
        Assert.Equal(2, parsed.Images.Length);
        Assert.Equal(AssEffects.Full, parsed.Effects);

        var plain = BundledTools.ParseBitmap("0\n98\t你好世界\n\f");
        Assert.Single(plain.Images);
        Assert.Equal(AssEffects.None, plain.Effects);
    }

    [Fact]
    public void BundledToolsResolvesLinuxX64AndArm64Only()
    {
        Assert.Equal("linux-x64", BundledTools.RuntimeFolderFor(isLinux: true, Architecture.X64));
        Assert.Equal("linux-arm64", BundledTools.RuntimeFolderFor(isLinux: true, Architecture.Arm64));
        Assert.Null(BundledTools.RuntimeFolderFor(isLinux: false, Architecture.Arm64));
        Assert.Null(BundledTools.RuntimeFolderFor(isLinux: true, Architecture.X86));
    }

    [Fact]
    public void SampleWindowsSkipsSmallOrShortFilesAndCoversTimelineForLargeMovies()
    {
        const long gib = 1L * 1024 * 1024 * 1024;
        Assert.Empty(Recognition.TextSampleWindows(durationSeconds: 7200, fileBytes: gib - 1));
        Assert.Empty(Recognition.TextSampleWindows(durationSeconds: 1100, fileBytes: 10 * gib));
        // 24 分钟高码率蓝光动漫单集应启用抽样且首窗覆盖 OP 区域
        var anime = Recognition.TextSampleWindows(durationSeconds: 24 * 60, fileBytes: 3 * gib);
        Assert.Equal(5, anime.Length);
        Assert.True(anime[0].StartSeconds < 90);

        var primary = Recognition.TextSampleWindows(durationSeconds: 7200, fileBytes: 40 * gib);
        Assert.Equal(5, primary.Length);
        Assert.All(primary, w => Assert.Equal(90, w.DurationSeconds));
        Assert.True(primary[0].StartSeconds < 1200);
        Assert.True(primary[2].StartSeconds > 3000 && primary[2].StartSeconds < 4200);
        Assert.True(primary[4].StartSeconds > 6000);
        for (int i = 1; i < primary.Length; i++)
            Assert.True(primary[i].StartSeconds >= primary[i - 1].StartSeconds + primary[i - 1].DurationSeconds);

        var progressive = Recognition.ProgressiveTextSampleWindows(durationSeconds: 7200, fileBytes: 40 * gib);
        Assert.Equal(4, progressive.Length);
        Assert.All(progressive, w => Assert.Equal(90, w.DurationSeconds));
        Assert.True(progressive[0].StartSeconds > primary[0].StartSeconds + primary[0].DurationSeconds);
        Assert.True(progressive[0].StartSeconds < primary[1].StartSeconds);

        // 前半段踩空向后偏移，后半段踩空向前偏移避开片尾字幕表
        var earlyRetry = Assert.IsType<(double StartSeconds, double DurationSeconds)>(
            Recognition.ShiftedRetryWindow(durationSeconds: 7200, failedStartSeconds: primary[0].StartSeconds));
        Assert.True(earlyRetry.StartSeconds > primary[0].StartSeconds);

        var lateRetry = Assert.IsType<(double StartSeconds, double DurationSeconds)>(
            Recognition.ShiftedRetryWindow(durationSeconds: 7200, failedStartSeconds: primary[4].StartSeconds));
        Assert.True(lateRetry.StartSeconds < primary[4].StartSeconds);
    }

    [Fact]
    public void TextEvidenceSettledRequiresResolvedChineseScriptWhenChinesePresent()
    {
        Assert.False(Recognition.IsTextEvidenceSettled(Language.Unknown, ""));
        Assert.True(Recognition.IsTextEvidenceSettled(Language.Unknown, "en"));
        Assert.True(Recognition.IsTextEvidenceSettled(Language.Unknown, "en,ja"));
        Assert.False(Recognition.IsTextEvidenceSettled(Language.Chinese, "zh"));
        Assert.False(Recognition.IsTextEvidenceSettled(Language.Chinese, "zh,en"));
        Assert.True(Recognition.IsTextEvidenceSettled(Language.Simplified, "zh,en"));
        Assert.True(Recognition.IsTextEvidenceSettled(Language.Traditional, "zh,ja"));
    }

    [Fact]
    public void RecognitionAssMergesMultipleSampledWindowFilesWithAbsoluteTimestamps()
    {
        // 模拟 3 个窗口各自带 [Script Info] / [Events] 头部合并后的 ASS 行序列
        var merged = new List<string>();
        int[] baseMinutes = [12, 48, 86];
        foreach (int totalMinutes in baseMinutes)
        {
            int hours = totalMinutes / 60;
            int minutes = totalMinutes % 60;
            merged.Add("[Script Info]");
            merged.Add("Title: Window");
            merged.Add("[Events]");
            merged.Add("Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text");
            for (int i = 0; i < 5; i++)
            {
                int sec = i * 5;
                merged.Add($"Dialogue: 0,{hours}:{minutes:D2}:{sec:D2}.00,{hours}:{minutes:D2}:{sec + 2:D2}.00,Default,,0,0,0,,{{\\move(0,0,10,10)}}Sample {totalMinutes}-{i}");
            }
        }
        var (cues, effects) = Recognition.Ass(merged);
        Assert.Equal(15, cues.Count);
        Assert.Equal(AssEffects.Full, effects);
    }

    [Fact]
    public void DiscFallbackLanguageNormalizesOnlyKnownNonCjkCodes()
    {
        // 蓝光原盘 .mpls 非中英日外语码正常规范化为两位标准码，用于 OCR 未覆盖字库时的兜底展示
        Assert.Equal("fr", Recognition.NormalizeKnownNonCjkLanguage("fra"));
        Assert.Equal("th", Recognition.NormalizeKnownNonCjkLanguage("tha"));
        Assert.Equal("el", Recognition.NormalizeKnownNonCjkLanguage("ell"));
        Assert.Equal("泰语", TitleRules.FormatTitle(Language.Unknown, "th"));
        Assert.Equal("希腊语", TitleRules.FormatTitle(Language.Unknown, "el"));

        // 中/英/日/未标注以及错标码 ace 均不走外语兜底
        Assert.Null(Recognition.NormalizeKnownNonCjkLanguage("zho"));
        Assert.Null(Recognition.NormalizeKnownNonCjkLanguage("eng"));
        Assert.Null(Recognition.NormalizeKnownNonCjkLanguage("jpn"));
        Assert.Null(Recognition.NormalizeKnownNonCjkLanguage("und"));
        Assert.Null(Recognition.NormalizeKnownNonCjkLanguage("ace"));
    }

    [Fact]
    public void DiscSubtitleProbeAllowsDummyAudioPidAndBdmvFolderRows()
    {
        // 模拟《信条》ISO 中的 0x1fff 占位音轨 + 《本杰明·巴顿奇事》BDMV 中 Jellyfin 缺失 TimeBase 且预填语言标签的场景
        var ffprobeJson = """
            {
              "format": { "format_name": "mpegts" },
              "streams": [
                { "index": 0, "codec_type": "video", "codec_name": "h264", "time_base": "1/90000", "id": "0x1011", "disposition": { "default": 0, "forced": 0, "hearing_impaired": 0 } },
                { "index": 1, "codec_type": "audio", "codec_name": "ac3", "time_base": "1/90000", "id": "0x1fff", "disposition": { "default": 0, "forced": 0, "hearing_impaired": 0 } },
                { "index": 2, "codec_type": "subtitle", "codec_name": "hdmv_pgs_subtitle", "time_base": "1/90000", "id": "0x1200", "disposition": { "default": 0, "forced": 0, "hearing_impaired": 0 } }
              ]
            }
            """;
        var diagnostics = "[bluray @ 0x1234] selected 00450.mpls\n";
        DiscSubtitleProbe.Row[] rows =
        [
            new(0, "video", "h264", null, null, false, false, false),
            new(1, "audio", "AC3", null, "eng", false, false, false),
            new(2, "subtitle", "pgssub", null, "zho", false, false, false),
        ];

        var probe = DiscSubtitleProbe.Parse(ffprobeJson, diagnostics, rows);
        Assert.Equal(450, probe.Playlist);
        Assert.Equal(0x1200, probe.Pid(2));
        Assert.True(probe.MatchesRows(rows));
    }

    [Fact]
    public void DiscSubtitleProbeStillRejectsInvalidSubtitlePid()
    {
        var ffprobeJson = """
            {
              "format": { "format_name": "mpegts" },
              "streams": [
                { "index": 0, "codec_type": "subtitle", "codec_name": "hdmv_pgs_subtitle", "time_base": "1/90000", "id": "0x1fff", "disposition": { "default": 0, "forced": 0, "hearing_impaired": 0 } }
              ]
            }
            """;
        DiscSubtitleProbe.Row[] rows = [new(0, "subtitle", "pgssub", "1/90000", null, false, false, false)];
        Assert.Throws<InvalidDataException>(() =>
            DiscSubtitleProbe.Parse(ffprobeJson, "[bluray @ 0x1234] selected 00001.mpls\n", rows));
    }


    [Fact]
    public void DiscProbeExtractsVideoAndImmersiveAudioSpecs()
    {
        const string uhdJson = """
            [
              {
                "id": "0x1011",
                "codec_type": "video",
                "codec_name": "hevc",
                "width": 3840,
                "height": 2160,
                "avg_frame_rate": "24000/1001",
                "color_transfer": "smpte2084"
              },
              {
                "id": "0x1100",
                "codec_type": "audio",
                "codec_name": "truehd",
                "profile": "Dolby TrueHD + Dolby Atmos"
              },
              {
                "id": "0x1101",
                "codec_type": "audio",
                "codec_name": "dts",
                "profile": "DTS-HD MA + DTS:X"
              }
            ]
            """;
        using var uhdDoc = System.Text.Json.JsonDocument.Parse(uhdJson);
        var uhd = DiscProbe.ClassifyStreams(uhdDoc.RootElement, 807);
        Assert.NotNull(uhd);
        Assert.Equal("no-enhancement-layer", uhd!.Status);
        Assert.Equal("HEVC", uhd.VideoCodec);
        Assert.Equal(3840, uhd.Width);
        Assert.Equal(2160, uhd.Height);
        Assert.Equal(23.976, uhd.FrameRate);
        Assert.Equal("HDR10", uhd.DynamicRange);
        Assert.NotNull(uhd.ImmersiveAudio);
        Assert.Equal(["Dolby Atmos", "DTS:X"], uhd.ImmersiveAudio!);

        const string sdrJson = """
            [
              {
                "id": "0x1011",
                "codec_type": "video",
                "codec_name": "h264",
                "width": 1920,
                "height": 1080,
                "avg_frame_rate": "0/0",
                "r_frame_rate": "24000/1001"
              }
            ]
            """;
        using var sdrDoc = System.Text.Json.JsonDocument.Parse(sdrJson);
        var sdr = DiscProbe.ClassifyStreams(sdrDoc.RootElement, 1);
        Assert.NotNull(sdr);
        Assert.Equal("no-enhancement-layer", sdr!.Status);
        Assert.Equal("H.264", sdr.VideoCodec);
        Assert.Equal(1920, sdr.Width);
        Assert.Equal(1080, sdr.Height);
        Assert.Equal(23.976, sdr.FrameRate);
        Assert.Equal("SDR", sdr.DynamicRange);
        Assert.Null(sdr.ImmersiveAudio);

        const string hdr10PlusJson = """
            [
              {
                "id": "0x1011",
                "codec_type": "video",
                "codec_name": "hevc",
                "width": 3840,
                "height": 2160,
                "avg_frame_rate": "24/1",
                "color_transfer": "smpte2084",
                "side_data_list": [{ "side_data_type": "HDR Dynamic Metadata SMPTE2094-40 (HDR10+)" }]
              },
              {
                "id": "0x1015",
                "codec_type": "video",
                "codec_name": "hevc",
                "width": 1920,
                "height": 1080
              }
            ]
            """;
        using var plusDoc = System.Text.Json.JsonDocument.Parse(hdr10PlusJson);
        Assert.Null(DiscProbe.ClassifyStreams(plusDoc.RootElement, 800));
        var plusSpecs = DiscProbe.ExtractSpecs(plusDoc.RootElement);
        Assert.Equal("HDR10+", plusSpecs.DynamicRange);
        Assert.Equal(24.0, plusSpecs.FrameRate);
    }

    [Fact]
    public void SettingsHtmlMustNotUseTemplateLiteralInterpolationForJellyfinGlobalize()
    {
        // Jellyfin Web 的 globalize.translateHtml 会把 HTML 中的 ${...} 占位符直接剥离，页面脚本严禁使用 `${...}`。
        using var stream = typeof(TitleRules).Assembly.GetManifestResourceStream("Jellyfin.Plugin.MaftySubtitleTitles.Settings.html");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!);
        var html = reader.ReadToEnd();
        Assert.DoesNotContain("${", html, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSampleWindowArgsPlacesOutputToAfterInputForEachTrack()
    {
        var args = Recognition.BuildSampleWindowArgs(
            "/media/movie.mkv",
            (120, 90),
            [(2, "ass", "/tmp/p0_2.ass"), (3, "srt", "/tmp/p0_3.srt")]);

        int inputIdx = args.IndexOf("-i");
        Assert.True(inputIdx > 0);
        // 输入端不得放 -t（-copyts 下对稀疏字幕流不会截断）。
        Assert.DoesNotContain("-t", args.Take(inputIdx));
        Assert.Contains("-copyts", args.Take(inputIdx));
        Assert.Equal("120", args[args.IndexOf("-ss") + 1]);

        // 每个输出轨均在 -i 之后带输出端 -to 210（120 + 90）。
        var toIndices = Enumerable.Range(0, args.Count).Where(i => args[i] == "-to").ToArray();
        Assert.Equal(2, toIndices.Length);
        Assert.All(toIndices, idx =>
        {
            Assert.True(idx > inputIdx);
            Assert.Equal("210", args[idx + 1]);
        });
    }

    [Fact]
    public void DiscStreamsMatchRecordRejectsReindexedOrUnrecordedSubtitles()
    {
        (int Index, string? Codec)[] recordedTracks = [(4, "pgssub")];
        (int Index, string? Codec)[] recordedIssues = [(5, "pgssub")];
        (int Index, string? Codec)[] current = [(4, "pgssub"), (5, "pgssub")];

        Assert.True(Recognition.DiscStreamsMatchRecord(recordedTracks, recordedIssues, current));

        // 流索引重排或新增未扫描轨道时应判失效，防止按旧 Index 错配标题。
        Assert.False(Recognition.DiscStreamsMatchRecord(recordedTracks, recordedIssues, [(6, "pgssub"), (5, "pgssub")]));
        Assert.False(Recognition.DiscStreamsMatchRecord(recordedTracks, recordedIssues, [(4, "pgssub"), (5, "pgssub"), (6, "pgssub")]));
        Assert.False(Recognition.DiscStreamsMatchRecord(recordedTracks, recordedIssues, []));
    }

}
