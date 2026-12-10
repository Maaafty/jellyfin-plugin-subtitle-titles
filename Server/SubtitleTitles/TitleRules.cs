using System.Globalization;

namespace Jellyfin.Plugin.MaftySubtitleTitles;

// 保留旧枚举成员数值，确保升级后可无缝反序列化历史扫描缓存 JSON。
internal enum Language { Unknown, Chinese, Simplified, Traditional, ChineseEnglish, SimplifiedEnglish, TraditionalEnglish }

/// <summary>
/// 仅依据字幕正文或 OCR 实测结果生成干净的展示语言名，不依赖原标题关键词也不做冲突拦截。
/// </summary>
internal static class TitleRules
{
    internal static string? FormatTitle(Language detected, string? languages)
    {
        var codes = (languages ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (codes.Length == 0 && detected != Language.Unknown)
            codes = Bilingual(detected) ? ["zh", "en"] : ["zh"];
        if (codes.Length == 0) return null;

        var script = Script(detected);
        var hasChinese = codes.Contains("zh", StringComparer.Ordinal);
        var others = codes.Where(code => code != "zh").Order(StringComparer.Ordinal).ToArray();
        var chinese = script switch
        {
            Language.Simplified => "简体中文",
            Language.Traditional => "繁体中文",
            _ => "中文",
        };
        return (hasChinese, others.Length) switch
        {
            (false, 0) => null,
            (true, 0) => chinese,
            (true, 1) when others[0] == "en" => script switch
            {
                Language.Simplified => "简英双语",
                Language.Traditional => "繁英双语",
                _ => "中英双语",
            },
            (true, 1) when others[0] == "ja" => script switch
            {
                Language.Simplified => "简日双语",
                Language.Traditional => "繁日双语",
                _ => "中日双语",
            },
            (true, _) => chinese + " / " + string.Join(" / ", others.Select(LanguageName)),
            _ => string.Join(" / ", others.Select(LanguageName)),
        };
    }

    private static string LanguageName(string code) => code switch
    {
        "en" => "英语",
        "ja" => "日语",
        "ko" => "韩语",
        "fr" => "法语",
        "de" => "德语",
        "es" => "西班牙语",
        "ru" => "俄语",
        "it" => "意大利语",
        "pt" => "葡萄牙语",
        "ar" => "阿拉伯语",
        "th" => "泰语",
        "vi" => "越南语",
        "yue" => "粤语",
        "cs" => "捷克语",
        _ => SafeEnglishName(code),
    };

    private static string SafeEnglishName(string code)
    {
        try { return CultureInfo.GetCultureInfo(code).EnglishName; }
        catch (CultureNotFoundException) { return code; }
    }

    private static Language Script(Language language) => language switch
    {
        Language.Simplified or Language.SimplifiedEnglish => Language.Simplified,
        Language.Traditional or Language.TraditionalEnglish => Language.Traditional,
        _ => Language.Unknown,
    };

    private static bool Bilingual(Language language)
        => language is Language.ChineseEnglish or Language.SimplifiedEnglish or Language.TraditionalEnglish;
}
