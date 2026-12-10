using System.Runtime.InteropServices;
using Xunit;

namespace Jellyfin.Plugin.MaftySubtitleTitles.Tests;

public sealed class SubtitleRulesTests
{
    [Fact]
    public void TitleRulesReplacesGenericLanguageAndPreservesFansubGroup()
    {
        var proposed = TitleRules.Suggest("[字幕组] 校对版", Language.SimplifiedEnglish, AssEffects.None, out var conflict, "zh,en");
        Assert.False(conflict);
        Assert.Equal("简英双语 · [字幕组] 校对版", proposed);

        var withFullFx = TitleRules.Suggest("简体中文 [澄空学园]", Language.Simplified, AssEffects.Full, out var fxConflict, "zh,ja");
        Assert.False(fxConflict);
        Assert.Equal("简日双语 · 特效 · [澄空学园]", withFullFx);
    }

    [Fact]
    public void TitleRulesSupportsSimplifiedTraditionalEnglishAndJapaneseBilingualPairs()
    {
        Assert.Equal("简英双语", TitleRules.Suggest("中文", Language.Simplified, AssEffects.None, out var c1, "zh,en"));
        Assert.False(c1);
        Assert.Equal("繁英双语", TitleRules.Suggest("中文", Language.Traditional, AssEffects.None, out var c2, "zh,en"));
        Assert.False(c2);
        Assert.Equal("简日双语", TitleRules.Suggest("中文", Language.Simplified, AssEffects.None, out var c3, "zh,ja"));
        Assert.False(c3);
        Assert.Equal("繁日双语", TitleRules.Suggest("中文", Language.Traditional, AssEffects.None, out var c4, "zh,ja"));
        Assert.False(c4);
        Assert.Equal("日语", TitleRules.Suggest("", Language.Unknown, AssEffects.None, out var c5, "ja"));
        Assert.False(c5);
    }

    [Fact]
    public void TitleRulesDetectsScriptConflictWithoutOverwritingOriginal()
    {
        var proposed = TitleRules.Suggest("繁体中文 [字幕组]", Language.Simplified, AssEffects.None, out var conflict, "zh");
        Assert.True(conflict);
        Assert.Equal("繁体中文 [字幕组]", proposed);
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

        var windows = Recognition.TextSampleWindows(durationSeconds: 7200, fileBytes: 40 * gib);
        Assert.Equal(5, windows.Length);
        Assert.All(windows, w => Assert.Equal(120, w.DurationSeconds));
        // 确认前中后三段均有覆盖且互不重叠
        Assert.True(windows[0].StartSeconds < 1200);
        Assert.True(windows[2].StartSeconds > 3000 && windows[2].StartSeconds < 4200);
        Assert.True(windows[4].StartSeconds > 6000);
        for (int i = 1; i < windows.Length; i++)
            Assert.True(windows[i].StartSeconds >= windows[i - 1].StartSeconds + windows[i - 1].DurationSeconds);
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
