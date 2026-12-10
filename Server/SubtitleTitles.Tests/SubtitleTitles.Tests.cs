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
}
