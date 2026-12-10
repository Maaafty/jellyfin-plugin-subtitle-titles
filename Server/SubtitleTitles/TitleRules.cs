using System.Globalization;
using System.Text;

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
        "nl" => "荷兰语",
        "pl" => "波兰语",
        "sv" => "瑞典语",
        "tr" => "土耳其语",
        "hu" => "匈牙利语",
        "da" => "丹麦语",
        "no" or "nb" or "nn" => "挪威语",
        "fi" => "芬兰语",
        "ro" => "罗马尼亚语",
        "lt" => "立陶宛语",
        "el" => "希腊语",
        "he" or "iw" => "希伯来语",
        "uk" => "乌克兰语",
        "id" => "印尼语",
        "ms" => "马来语",
        "hi" => "印地语",
        "bg" => "保加利亚语",
        "hr" => "克罗地亚语",
        "sk" => "斯洛伐克语",
        "sl" => "斯洛文尼亚语",
        "sr" => "塞尔维亚语",
        "lv" => "拉脱维亚语",
        "et" => "爱沙尼亚语",
        "ca" => "加泰罗尼亚语",
        "is" => "冰岛语",
        "fa" => "波斯语",
        "ur" => "乌尔都语",
        "bn" => "孟加拉语",
        "ta" => "泰米尔语",
        "te" => "泰卢固语",
        "tl" => "他加禄语",
        "bs" => "波斯尼亚语",
        "mk" => "马其顿语",
        "sq" => "阿尔巴尼亚语",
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

    private const int MaxDisambiguatorLength = 18;

    /// <summary>
    /// 同片源存在多条相同识别语言（撞名）时，自动剥离各原标题在任意位置共有的重复词块，
    /// 仅保留每条轨道独有的核心区分信息（如字幕组、配音版本），不撞名则保持纯语言名。
    /// </summary>
    internal static Dictionary<int, string?> Disambiguate(
        IReadOnlyList<(int Index, string? DetectedTitle, string? OriginalTitle)> tracks)
    {
        var result = new Dictionary<int, string?>(tracks.Count);
        foreach (var track in tracks)
            result[track.Index] = track.DetectedTitle;

        foreach (var group in tracks.Where(t => !string.IsNullOrEmpty(t.DetectedTitle))
                     .GroupBy(t => t.DetectedTitle!, StringComparer.Ordinal))
        {
            var items = group.ToArray();
            if (items.Length < 2) continue;

            var tokenized = new Dictionary<int, List<string>>(items.Length);
            foreach (var item in items)
            {
                var raw = item.OriginalTitle?.Trim();
                if (string.IsNullOrEmpty(raw) || IsPlaceholderTitle(raw)
                    || string.Equals(raw, group.Key, StringComparison.OrdinalIgnoreCase))
                    continue;
                var tokens = TokenizeOriginalTitle(raw);
                if (tokens.Count > 0)
                    tokenized[item.Index] = tokens;
            }
            if (tokenized.Count == 0) continue;

            // 仅当至少两条撞名轨带有原标题时，才剔除在所有非空原标题里都出现过的公共词块（不限前后位置或顺序）。
            var common = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (tokenized.Count >= 2)
            {
                bool first = true;
                foreach (var tokens in tokenized.Values)
                {
                    var current = new HashSet<string>(tokens, StringComparer.OrdinalIgnoreCase);
                    if (first)
                    {
                        common.UnionWith(current);
                        first = false;
                    }
                    else
                    {
                        common.IntersectWith(current);
                    }
                }
            }

            var labels = new Dictionary<int, string>(tokenized.Count);
            foreach (var (index, tokens) in tokenized)
            {
                var unique = new List<string>(tokens.Count);
                foreach (var token in tokens)
                {
                    if (!common.Contains(token) && !unique.Contains(token, StringComparer.OrdinalIgnoreCase))
                        unique.Add(token);
                }
                if (unique.Count == 0) continue;
                var joined = Abbreviate(string.Join(" · ", unique), MaxDisambiguatorLength);
                if (joined.Length > 0 && !string.Equals(joined, group.Key, StringComparison.OrdinalIgnoreCase))
                    labels[index] = joined;
            }

            if (labels.Count > 0)
            {
                // 仅在确实产生有效区分时附加副标签；全相同则交由下方统一版本编号兜底。
                var distinctLabels = new HashSet<string>(labels.Values, StringComparer.OrdinalIgnoreCase);
                if (!(distinctLabels.Count == 1 && labels.Count == items.Length))
                {
                    foreach (var item in items)
                    {
                        if (labels.TryGetValue(item.Index, out var detail))
                            result[item.Index] = $"{group.Key} · {detail}";
                    }
                }
            }
        }

        // 终极兜底：经过原标题词块剥离后仍撞名（如无原标题的蓝光原盘多条简体中文），
        // 直接在服务端按轨序补齐「· 版本 1 / · 版本 2」，确保插件抽屉与客户端看到的最终标题 1:1 一致且绝不重名。
        var ordered = tracks.OrderBy(t => t.Index).ToArray();
        var finalGroups = ordered
            .Select(t => (t.Index, Title: result[t.Index]))
            .Where(x => !string.IsNullOrEmpty(x.Title))
            .GroupBy(x => x.Title!, StringComparer.Ordinal);
        foreach (var dup in finalGroups)
        {
            var members = dup.ToArray();
            if (members.Length < 2) continue;
            for (int i = 0; i < members.Length; i++)
                result[members[i].Index] = $"{dup.Key} · 版本 {i + 1}";
        }

        return result;
    }

    internal static List<string> TokenizeOriginalTitle(string raw)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        int i = 0;

        void Flush()
        {
            var token = current.ToString().Trim(' ', '\t', '-', '–', '—', '_', '.', '·', ':', '：', '|', '/', '／');
            current.Clear();
            if (token.Length > 0) tokens.Add(token);
        }

        while (i < raw.Length)
        {
            char c = raw[i];
            if (TryGetClosingBracket(c, out char closing))
            {
                Flush();
                int end = raw.IndexOf(closing, i + 1);
                if (end > i + 1)
                {
                    // 成对括号内部优先保持整体（保留 GP-CCTV、動漫國×惡魔島 等），仅按空格和显式分隔符拆分。
                    var inner = raw[(i + 1)..end];
                    foreach (var part in inner.Split([' ', '\t', '/', '／', '·', '|', '：'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var cleaned = part.Trim('-', '–', '—', '_');
                        if (cleaned.Length > 0) tokens.Add(cleaned);
                    }
                    i = end + 1;
                    continue;
                }
                i++;
                continue;
            }

            if (c is ' ' or '\t' or '/' or '／' or '·' or '|' or ':' or '：' or ',' or '，')
            {
                Flush();
                i++;
                continue;
            }

            // 括号边界紧邻的连字符（如 中文(繁)-[字幕组]）当作分隔符；词内部的连字符（如 TX-CHS）保留。
            if (c is '-' or '–' or '—' && (current.Length == 0 || (i + 1 < raw.Length && TryGetClosingBracket(raw[i + 1], out _))))
            {
                Flush();
                i++;
                continue;
            }

            current.Append(c);
            i++;
        }
        Flush();
        return tokens;
    }

    private static bool TryGetClosingBracket(char open, out char close)
    {
        close = open switch
        {
            '[' => ']',
            '【' => '】',
            '(' => ')',
            '（' => '）',
            '{' => '}',
            _ => '\0',
        };
        return close != '\0';
    }

    private static string Abbreviate(string text, int maxLength)
        => text.Length <= maxLength ? text : string.Concat(text.AsSpan(0, maxLength - 1).TrimEnd(), "…");

    private static bool IsPlaceholderTitle(string raw) => raw.ToLowerInvariant() switch
    {
        "" or "und" or "unknown" or "undefined" or "undetermined" or "未知" or "未定义" or "未定義" or "未指定" or "无标题" or "無標題" => true,
        _ => false,
    };
}
