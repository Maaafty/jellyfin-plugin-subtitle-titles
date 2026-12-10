using System.Runtime.InteropServices;
using Xunit;

namespace Jellyfin.Plugin.MaftySubtitleTitles.Tests;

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
        Assert.Empty(Recognition.TextSampleWindows(durationSeconds: 1400, fileBytes: 10 * gib));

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
}
