using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.MaftySubtitleTitles;

internal enum AssEffects { None, Limited, Full }

internal static partial class Recognition
{
    private const double MinimumBitmapOcr = 55;
    private const double MinimumBitmapLineWeight = .40;
    private const double BitmapRegionCap = 2;
    private const double MinimumBitmapSupport = 2;
    private const double MinimumBitmapOutsidePeak = .55;
    private const long TextSampleThresholdBytes = 1L * 1024 * 1024 * 1024;
    private const double TextSampleMinimumDurationSeconds = 20 * 60;
    private const double TextSampleWindowSeconds = 90;
    // 首窗覆盖片头（4%，约番剧第 1 分钟 OP / 电影第 4～5 分钟），其余均匀覆盖全片前中后段。
    private static readonly double[] PrimarySamplePositions = [0.04, 0.26, 0.50, 0.74, 0.90];
    // 渐进补抽顺序：优先补前中后空档，每抽完一窗立即重判并早停。
    private static readonly double[] ProgressiveOffsetPositions = [0.15, 0.62, 0.38, 0.82];

    /// <summary>
    /// 首轮跳读抽样窗口（5 × 90 秒，覆盖前中后三段，大文件仅读约 6% 字节）。
    /// </summary>
    internal static (double StartSeconds, double DurationSeconds)[] TextSampleWindows(double durationSeconds, long fileBytes)
        => BuildSampleWindows(durationSeconds, fileBytes, PrimarySamplePositions, TextSampleWindowSeconds);

    /// <summary>
    /// 渐进式偏移补抽窗口序列（单窗 90 秒，配合逐窗重判早停）。
    /// </summary>
    internal static (double StartSeconds, double DurationSeconds)[] ProgressiveTextSampleWindows(double durationSeconds, long fileBytes)
        => BuildSampleWindows(durationSeconds, fileBytes, ProgressiveOffsetPositions, TextSampleWindowSeconds);

    /// <summary>
    /// 当单个首轮窗口失败或踩空（如片头、静音打斗或片尾字幕表）时，向片内小幅偏移 ±5% 生成重试窗口。
    /// </summary>
    internal static (double StartSeconds, double DurationSeconds)? ShiftedRetryWindow(double durationSeconds, double failedStartSeconds)
    {
        if (durationSeconds < TextSampleMinimumDurationSeconds) return null;
        double shift = Math.Max(TextSampleWindowSeconds, Math.Floor(durationSeconds * 0.05));
        // 前半段踩空向后偏移避开片头，后半段踩空向前偏移避开片尾滚动字幕表。
        double nextStart = failedStartSeconds >= durationSeconds * 0.5
            ? Math.Max(0, failedStartSeconds - shift)
            : Math.Min(durationSeconds - 10, failedStartSeconds + shift);
        if (Math.Abs(nextStart - failedStartSeconds) < 10) return null;
        double remaining = durationSeconds - nextStart;
        if (remaining < 10) return null;
        return (nextStart, Math.Min(TextSampleWindowSeconds, remaining));
    }

    private static (double StartSeconds, double DurationSeconds)[] BuildSampleWindows(
        double durationSeconds, long fileBytes, double[] positions, double windowSeconds)
    {
        if (fileBytes < TextSampleThresholdBytes || durationSeconds < TextSampleMinimumDurationSeconds)
            return [];
        var windows = new List<(double Start, double Duration)>(positions.Length);
        foreach (double fraction in positions)
        {
            double start = Math.Floor(durationSeconds * fraction);
            double remaining = durationSeconds - start;
            if (remaining < 10) continue;
            windows.Add((start, Math.Min(windowSeconds, remaining)));
        }
        return windows.Count >= 3 ? windows.ToArray() : [];
    }

    /// <summary>
    /// 将蓝光原盘 .mpls STN_table 中的非中/英/日官方外语代码（ISO 639-2 / 639-1）规范化为标准两位代码，
    /// 仅在 PP-OCRv5 实测完成且无法识别（如泰语/俄语/希腊语/韩语等模型未覆盖文字）时作兜底显示，不用于跳过扫描。
    /// </summary>
    internal static string? NormalizeKnownNonCjkLanguage(string? trackLanguage)
    {
        if (string.IsNullOrWhiteSpace(trackLanguage)) return null;
        var trimmed = trackLanguage.Trim();
        int sep = trimmed.IndexOfAny(['-', '_']);
        var primary = (sep > 0 ? trimmed[..sep] : trimmed).ToLowerInvariant();
        return primary switch
        {
            "fr" or "fra" or "fre" => "fr",
            "de" or "deu" or "ger" => "de",
            "es" or "spa" => "es",
            "pt" or "por" => "pt",
            "it" or "ita" => "it",
            "ru" or "rus" => "ru",
            "ko" or "kor" => "ko",
            "ar" or "ara" => "ar",
            "th" or "tha" => "th",
            "vi" or "vie" => "vi",
            "id" or "ind" => "id",
            "ms" or "msa" or "may" => "ms",
            "nl" or "nld" or "dut" => "nl",
            "pl" or "pol" => "pl",
            "tr" or "tur" => "tr",
            "sv" or "swe" => "sv",
            "no" or "nor" or "nb" or "nob" or "nn" or "nno" => "no",
            "da" or "dan" => "da",
            "fi" or "fin" => "fi",
            "cs" or "ces" or "cze" => "cs",
            "hu" or "hun" => "hu",
            "el" or "ell" or "gre" => "el",
            "he" or "heb" or "iw" => "he",
            "ro" or "ron" or "rum" => "ro",
            "uk" or "ukr" => "uk",
            "bg" or "bul" => "bg",
            "hr" or "hrv" => "hr",
            "sk" or "slk" or "slo" => "sk",
            "sl" or "slv" => "sl",
            "sr" or "srp" => "sr",
            "lt" or "lit" => "lt",
            "lv" or "lav" => "lv",
            "et" or "est" => "et",
            "ca" or "cat" => "ca",
            "is" or "isl" or "ice" => "is",
            "hi" or "hin" => "hi",
            "ta" or "tam" => "ta",
            "te" or "tel" => "te",
            "bn" or "ben" => "bn",
            "fa" or "fas" or "per" => "fa",
            "ur" or "urd" => "ur",
            "tl" or "tgl" or "fil" => "tl",
            "bs" or "bos" => "bs",
            "mk" or "mkd" or "mac" => "mk",
            "sq" or "sqi" or "alb" => "sq",
            _ => null,
        };
    }

    /// 判断抽样识别结果是否已足够确定（语言明确，且含中文时已区分简繁）。
    /// </summary>
    internal static bool IsTextEvidenceSettled(Language chinese, string languages)
    {
        if (string.IsNullOrEmpty(languages)) return false;
        bool hasChinese = false;
        foreach (var range in languages.AsSpan().Split(','))
            if (languages.AsSpan()[range].SequenceEqual("zh")) { hasChinese = true; break; }
        return !hasChinese || chinese is Language.Simplified or Language.Traditional;
    }

    /// <summary>
    /// 构造大文件文本字幕跳读抽样的 FFmpeg 参数：
    /// -copyts 下输入端 -t 不会截断仅映射稀疏字幕流的解复用，必须在每个输出端通过 -to 指定绝对截止时刻。
    /// </summary>
    internal static List<string> BuildSampleWindowArgs(
        string mediaPath,
        (double StartSeconds, double DurationSeconds) window,
        IReadOnlyList<(int StreamIndex, string Format, string OutputPath)> outputs)
    {
        var startText = window.StartSeconds.ToString(CultureInfo.InvariantCulture);
        var endText = (window.StartSeconds + window.DurationSeconds).ToString(CultureInfo.InvariantCulture);
        var args = new List<string>(7 + outputs.Count * 8)
        {
            "-nostdin", "-v", "error", "-copyts",
            "-ss", startText,
            "-i", mediaPath,
        };
        foreach (var output in outputs)
        {
            args.AddRange(["-to", endText, "-map", $"0:{output.StreamIndex}",
                "-c:s", output.Format == "ass" ? "copy" : "srt", "-f", output.Format, output.OutputPath]);
        }
        return args;
    }

    /// <summary>
    /// 统一计算光盘源的当前文件指纹：目录型 BDMV 纳入全部 PLAYLIST/*.mpls 与 STREAM/*.m2ts 片段元数据，
    /// ISO 则记录路径、文件大小与修改时间，防止同路径换盘漏检。
    /// </summary>
    internal static string? FormatDiscMediaStamp(string path)
    {
        if (DiscVolume.FolderRoot(path) is not null)
            return DiscEditionStore.NavigationFingerprint(path);
        return DiscVolume.Stamp.Read(path) is { } s ? $"{s.Path}\t{s.Size}\t{s.Modified}" : null;
    }

    /// <summary>
    /// 光盘字幕缓存的统一介质有效性规则：MediaStamp 缺失、当前磁盘不可验证或不匹配时一律判失效。
    /// </summary>
    internal static bool HasMatchingDiscMediaStamp(string? recordedMediaStamp, string? sourcePath)
    {
        if (string.IsNullOrEmpty(sourcePath) || string.IsNullOrEmpty(recordedMediaStamp))
            return false;
        var current = FormatDiscMediaStamp(sourcePath);
        return !string.IsNullOrEmpty(current)
            && string.Equals(current, recordedMediaStamp, StringComparison.Ordinal);
    }

    /// <summary>
    /// 读取端与展示端使用的光盘字幕缓存新鲜度判定：强校验 MediaStamp 与字幕流清单一一对应。
    /// </summary>
    internal static bool IsDiscSubtitleCacheValid(
        string? recordedFingerprint,
        string? recordedMediaStamp,
        IReadOnlyList<(int Index, string? Codec)> recordedTracks,
        IReadOnlyList<(int Index, string? Codec)> recordedIssues,
        string? sourcePath,
        IReadOnlyList<(int Index, string? Codec)> currentSubtitles)
    {
        if (string.IsNullOrEmpty(recordedFingerprint)) return false;
        if (!HasMatchingDiscMediaStamp(recordedMediaStamp, sourcePath)) return false;
        return DiscStreamsMatchRecord(recordedTracks, recordedIssues, currentSubtitles);
    }

    /// <summary>
    /// 扫描端决定是否跳过重扫的光盘字幕缓存复用判定：与读取端共享同一条 MediaStamp 规则。
    /// </summary>
    internal static bool CanReuseDiscSubtitleCache(
        string? recordedFingerprint,
        string? recordedMediaStamp,
        string currentFingerprint,
        string? sourcePath)
        => !string.IsNullOrEmpty(recordedFingerprint)
            && string.Equals(recordedFingerprint, currentFingerprint, StringComparison.Ordinal)
            && HasMatchingDiscMediaStamp(recordedMediaStamp, sourcePath);

    /// <summary>
    /// 核对蓝光原盘缓存记录与当前字幕流列表是否一一对应，防止流索引重排后按旧 Index 错配标题与 PID。
    /// </summary>
    internal static bool DiscStreamsMatchRecord(
        IReadOnlyList<(int Index, string? Codec)> recordedTracks,
        IReadOnlyList<(int Index, string? Codec)> recordedIssues,
        IReadOnlyList<(int Index, string? Codec)> currentSubtitles)
    {
        if (currentSubtitles.Count == 0) return recordedTracks.Count == 0;
        foreach (var track in recordedTracks)
        {
            bool found = false;
            foreach (var stream in currentSubtitles)
            {
                if (stream.Index == track.Index && stream.Codec == track.Codec) { found = true; break; }
            }
            if (!found) return false;
        }
        foreach (var stream in currentSubtitles)
        {
            bool matched = false;
            foreach (var track in recordedTracks)
            {
                if (track.Index == stream.Index && track.Codec == stream.Codec) { matched = true; break; }
            }
            if (!matched)
            {
                foreach (var issue in recordedIssues)
                {
                    if (issue.Index == stream.Index && issue.Codec == stream.Codec) { matched = true; break; }
                }
            }
            if (!matched) return false;
        }
        return true;
    }

    private sealed class BitmapRegion
    {
        internal double Coverage;
        internal readonly Dictionary<string, double> Languages = new(StringComparer.Ordinal);
        internal readonly Dictionary<(string, string), double> Pairs = [];
    }

    private readonly record struct BitmapSupport(double Total, double Peak)
    {
        internal BitmapSupport Add(double weight) => new(Total + weight, Math.Max(Peak, weight));
        internal double OutsidePeak => Total - Peak;
    }

    private readonly struct BitmapEvidence(Dictionary<string, (string Code, string Key, double Confidence)> identities,
        Dictionary<(string Code, string Key), int> firstImage)
    {
        internal bool TryGet(BitmapLine line, int image, out string code, out double weight)
        {
            code = "";
            weight = 0;
            if (line.Confidence < MinimumBitmapOcr || !identities.TryGetValue(line.Text, out var identity)
                || firstImage[(identity.Code, identity.Key)] != image) return false;
            // These uncalibrated scores are attenuation factors, not estimated probabilities.
            weight = line.Confidence / 100 * identity.Confidence;
            code = identity.Code;
            return weight >= MinimumBitmapLineWeight;
        }
    }

    internal static async Task<(Language Chinese, string Languages)> DetectText(IEnumerable<string> cues, BundledTools tools,
        string work, CancellationToken ct)
    {
        var rows = new List<string[]>();
        var lines = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cue in cues.Distinct(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var parts = cue.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(line => line.Count(char.IsLetter) >= 5).ToArray();
            if (parts.Length == 0) continue;
            rows.Add(parts);
            foreach (var line in parts) lines.Add(line);
        }
        if (lines.Count < 8) return (Language.Unknown, "");
        var predictions = await PredictLanguages(lines, tools, work, ct).ConfigureAwait(false);
        var byLanguage = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (line, prediction) in predictions)
        {
            if (!byLanguage.TryGetValue(prediction.Code, out var evidence))
                byLanguage[prediction.Code] = evidence = new(StringComparer.Ordinal);
            evidence.Add(line);
        }
        if (byLanguage.Count == 0) return (Language.Unknown, "");
        var primary = byLanguage.OrderByDescending(pair => pair.Value.Count).ThenBy(pair => pair.Key, StringComparer.Ordinal).First();
        if (primary.Value.Count < 8) return (Language.Unknown, "");
        var paired = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!row.Any(line => predictions.GetValueOrDefault(line).Code == primary.Key)) continue;
            foreach (var line in row)
            {
                if (!predictions.TryGetValue(line, out var prediction) || prediction.Code == primary.Key) continue;
                if (!paired.TryGetValue(prediction.Code, out var evidence))
                    paired[prediction.Code] = evidence = new(StringComparer.Ordinal);
                evidence.Add(line);
            }
        }
        var languages = byLanguage.Where(pair => pair.Key == primary.Key ||
            (pair.Value.Count * 5L >= primary.Value.Count * 2L && paired.TryGetValue(pair.Key, out var evidence)
                && evidence.Count * 2L >= pair.Value.Count && evidence.Count >= 8))
            .Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
        var script = Language.Unknown;
        if (Array.IndexOf(languages, "zh") >= 0)
        {
            var catalog = new StringBuilder();
            foreach (var line in byLanguage["zh"]) catalog.AppendLine(line);
            script = await ChineseScript(catalog, tools, work, ct).ConfigureAwait(false);
        }
        return (script, string.Join(',', languages));
    }

    internal static async Task<(Language Chinese, string Languages)> DetectBitmap(BitmapImage[] images, BundledTools tools,
        string work, CancellationToken ct)
    {
        if (await FindBitmapEvidence(images, tools, work, chineseOnly: false, ct).ConfigureAwait(false)
            is not { } evidence) return (Language.Unknown, "");

        var regions = new Dictionary<int, BitmapRegion>();
        var strongest = new Dictionary<string, double>(StringComparer.Ordinal);
        var chinese = new StringBuilder();
        for (int i = 0; i < images.Length; i++)
        {
            var image = images[i];
            ct.ThrowIfCancellationRequested();
            double coverage = 0;
            foreach (var line in image.Lines)
            {
                if (!evidence.TryGet(line, i, out var code, out var weight)) continue;
                strongest[code] = Math.Max(weight, strongest.GetValueOrDefault(code));
                coverage = Math.Max(coverage, weight);
                if (code == "zh") chinese.AppendLine(line.Text);
            }
            if (coverage == 0) continue;
            if (!regions.TryGetValue(image.Segment, out var region)) regions[image.Segment] = region = new();
            region.Coverage += coverage;
            // Multiple wrapped lines of one language do not raise its vote. A pair is only as strong as its weaker line.
            foreach (var (code, weight) in strongest)
            {
                region.Languages[code] = region.Languages.GetValueOrDefault(code) + weight;
                foreach (var (other, otherWeight) in strongest)
                {
                    if (StringComparer.Ordinal.Compare(code, other) >= 0) continue;
                    var pair = (code, other);
                    region.Pairs[pair] = region.Pairs.GetValueOrDefault(pair) + Math.Min(weight, otherWeight);
                }
            }
            strongest.Clear();
        }

        var totals = new Dictionary<string, BitmapSupport>(StringComparer.Ordinal);
        var pairs = new Dictionary<(string, string), BitmapSupport>();
        double totalCoverage = 0;
        foreach (var region in regions.Values)
        {
            // Cap productive region mass, scaling its votes by the same factor. A dense region cannot swamp the others.
            var mass = Math.Min(region.Coverage, BitmapRegionCap);
            var scale = mass / region.Coverage;
            totalCoverage += mass;
            foreach (var (code, weight) in region.Languages)
                totals[code] = totals.GetValueOrDefault(code).Add(scale * weight);
            foreach (var (pair, weight) in region.Pairs)
                pairs[pair] = pairs.GetValueOrDefault(pair).Add(scale * weight);
        }
        if (totals.Count == 0) return (Language.Unknown, "");
        var primary = totals.OrderByDescending(pair => pair.Value.Total).ThenBy(pair => pair.Key, StringComparer.Ordinal).First();
        if (primary.Value.Total < MinimumBitmapSupport || primary.Value.OutsidePeak < MinimumBitmapOutsidePeak
            || primary.Value.Total < .55 * totalCoverage) return (Language.Unknown, "");

        var languages = new List<string> { primary.Key };
        foreach (var (code, support) in totals)
        {
            if (code == primary.Key) continue;
            var key = StringComparer.Ordinal.Compare(primary.Key, code) < 0 ? (primary.Key, code) : (code, primary.Key);
            var paired = pairs.GetValueOrDefault(key);
            // 单段内与主语言同屏出现的双语歌词（如插曲/片尾曲）不计入双语，也不应否决已跨段确认的主语言。
            bool singleRegionPaired = paired.Total >= .55 * support.Total && support.OutsidePeak < MinimumBitmapOutsidePeak;
            if (paired.Total >= MinimumBitmapSupport && paired.OutsidePeak >= MinimumBitmapOutsidePeak
                && paired.Total >= .30 * totalCoverage && paired.Total >= .55 * support.Total)
                languages.Add(code);
            else if (!singleRegionPaired && support.Total >= .75 && support.Total >= .18 * totalCoverage)
                return (Language.Unknown, ""); // A credible competing language without adequate pairing is not confident monolingual evidence.
        }
        languages.Sort(StringComparer.Ordinal);
        var script = languages.Contains("zh")
            ? await ChineseScript(chinese, tools, work, ct).ConfigureAwait(false) : Language.Unknown;
        return (script, string.Join(',', languages));
    }

    internal static async Task<Language> DetectBitmapScript(BitmapImage[] images, BundledTools tools, string work, CancellationToken ct)
    {
        if (await FindBitmapEvidence(images, tools, work, chineseOnly: true, ct).ConfigureAwait(false)
            is not { } evidence) return Language.Chinese;

        var chinese = new StringBuilder();
        var regions = new Dictionary<int, double>();
        for (int i = 0; i < images.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var image = images[i];
            double strongest = 0;
            foreach (var line in image.Lines)
            {
                if (!evidence.TryGet(line, i, out _, out var weight)) continue;
                chinese.AppendLine(line.Text);
                strongest = Math.Max(strongest, weight);
            }
            if (strongest > 0) regions[image.Segment] = regions.GetValueOrDefault(image.Segment) + strongest;
        }

        // The first pass already identified the languages. Only require independent Chinese OCR evidence here.
        var support = default(BitmapSupport);
        foreach (var weight in regions.Values) support = support.Add(Math.Min(weight, BitmapRegionCap));
        return support.Total >= MinimumBitmapSupport && support.OutsidePeak >= MinimumBitmapOutsidePeak
            ? await ChineseScript(chinese, tools, work, ct).ConfigureAwait(false) : Language.Chinese;
    }

    private static async Task<BitmapEvidence?> FindBitmapEvidence(BitmapImage[] images, BundledTools tools,
        string work, bool chineseOnly, CancellationToken ct)
    {
        var lines = new HashSet<string>(StringComparer.Ordinal);
        foreach (var image in images)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var line in image.Lines)
            {
                if (line.Confidence < MinimumBitmapOcr || lines.Contains(line.Text)) continue;
                if ((!chineseOnly && (line.Text.Count(char.IsLetter) >= 5 || Kana().Count(line.Text) >= 3))
                    || Han().Count(line.Text) >= 3) lines.Add(line.Text);
            }
        }
        if (lines.Count == 0) return null;
        var predictions = await PredictLanguages(lines, tools, work, ct).ConfigureAwait(false);
        var identities = new Dictionary<string, (string Code, string Key, double Confidence)>(StringComparer.Ordinal);
        foreach (var (text, prediction) in predictions)
        {
            if (!double.IsFinite(prediction.Confidence)
                || (chineseOnly ? prediction.Code != "zh" : prediction.Code == "zh" && !Han().IsMatch(text))) continue;
            identities.Add(text, (prediction.Code, BitmapKey(text), Math.Min(1, prediction.Confidence)));
        }

        // A line found in two images is not independent dialogue (even if only the punctuation or spacing differs).
        // Compare individual lines within their predicted language, not the full bitmap or the paired wording.
        var firstImage = new Dictionary<(string Code, string Key), int>();
        for (int i = 0; i < images.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var line in images[i].Lines)
            {
                if (!identities.TryGetValue(line.Text, out var identity)) continue;
                var key = (identity.Code, identity.Key);
                if (!firstImage.TryAdd(key, i) && firstImage[key] != i) firstImage[key] = -1;
            }
        }
        return new BitmapEvidence(identities, firstImage);
    }

    private static string BitmapKey(string text)
    {
        var key = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormKC))
            if (char.IsLetterOrDigit(c)) key.Append(char.ToUpperInvariant(c));
        return key.ToString();
    }

    private static async Task<Dictionary<string, (string Code, double Confidence)>> PredictLanguages(IEnumerable<string> lines,
        BundledTools tools, string work, CancellationToken ct)
    {
        var input = Path.Combine(work, "language-input.txt");
        await File.WriteAllLinesAsync(input, lines, ct).ConfigureAwait(false);
        var output = await tools.PredictLanguages(input, ct).ConfigureAwait(false);
        var predictions = new Dictionary<string, (string, double)>(StringComparer.Ordinal);
        using var reader = new StringReader(output);
        foreach (var line in lines)
        {
            var prediction = reader.ReadLine() ?? throw new InvalidDataException("Incomplete fastText language output.");
            int space = prediction.IndexOf(' ');
            const string prefix = "__label__";
            if (space <= prefix.Length || !prediction.StartsWith(prefix, StringComparison.Ordinal)
                || !double.TryParse(prediction.AsSpan(space + 1), CultureInfo.InvariantCulture, out var confidence) || confidence < .65) continue;
            var code = prediction[prefix.Length..space];
            if (code == "ja" && !Kana().IsMatch(line)) continue; // Han-only lines do not establish Japanese.
            if (code == "ko" && !Hangul().IsMatch(line)) continue;
            if (code == "zh" && NonChinese().IsMatch(line)) continue;
            predictions.Add(line, (code, confidence));
        }
        return predictions;
    }

    private static async Task<Language> ChineseScript(StringBuilder corpus, BundledTools tools, string work, CancellationToken ct)
    {
        var input = Path.Combine(work, "corpus.txt");
        await File.WriteAllTextAsync(input, corpus.ToString(), ct).ConfigureAwait(false);
        var simplified = await tools.Convert("t2s.json", input, ct).ConfigureAwait(false);
        var traditional = await tools.Convert("s2t.json", input, ct).ConfigureAwait(false);
        // Use distinct changed words/phrases as evidence, not repetition of the same name or OCR error.
        var originalLines = corpus.ToString().Split('\n');
        int toSimplified = Differences(originalLines, simplified), toTraditional = Differences(originalLines, traditional);
        if (toTraditional >= 5 && toTraditional >= 4 * toSimplified) return Language.Simplified;
        if (toSimplified >= 5 && toSimplified >= 4 * toTraditional) return Language.Traditional;
        return Language.Chinese;
    }

    private static int Differences(string[] original, string converted)
    {
        var changes = new HashSet<char>();
        foreach (var (a, b) in original.Zip(converted.Split('\n')))
        {
            if (a.Length != b.Length) continue;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i] && Han().IsMatch(a.AsSpan(i, 1))) changes.Add(a[i]);
        }
        return changes.Count;
    }

    internal static (List<string> Cues, AssEffects Effects) Ass(IEnumerable<string> lines)
    {
        bool events = false, hasEffects = false;
        var advancedMoments = new HashSet<TimeSpan>();
        var signMoments = new HashSet<TimeSpan>();
        var cues = new Dictionary<(string Start, string End), StringBuilder>();
        foreach (var line in lines)
        {
            if (line.StartsWith('[')) events = line.Equals("[Events]", StringComparison.OrdinalIgnoreCase);
            if (!events || !line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase)) continue;
            var fields = line[9..].Split(',', 10);
            if (fields.Length != 10) continue;
            var text = fields[9];
            var tags = Override().Matches(text);
            bool strong = false;
            bool positioned = false;
            bool styledSign = false;
            bool faded = false;
            foreach (Match tag in tags)
            {
                var value = tag.Value;
                if (!strong && AdvancedEffect().IsMatch(value)) strong = true;
                if (!positioned && PositionTag().IsMatch(value)) positioned = true;
                if (!styledSign && SignTransformTag().IsMatch(value)) styledSign = true;
                if (!faded && Fade().IsMatch(value)) faded = true;
            }
            bool sign = positioned && styledSign;
            hasEffects |= strong || sign || faded;
            if (TimeSpan.TryParse(fields[1], CultureInfo.InvariantCulture, out var timecode))
            {
                if (strong) advancedMoments.Add(timecode);
                if (sign) signMoments.Add(timecode);
            }
            var builder = new StringBuilder();
            bool drawing = false;
            int start = 0;
            foreach (Match tag in tags)
            {
                if (!drawing) builder.Append(text.AsSpan(start, tag.Index - start));
                foreach (Match mode in Drawing().Matches(tag.Value)) drawing = mode.Groups[1].Value.TrimStart('0').Length != 0;
                start = tag.Index + tag.Length;
            }
            if (!drawing) builder.Append(text.AsSpan(start));
            if (builder.Length == 0) continue;
            // A bilingual ASS often puts the two lines in separate Dialogue events over the same interval.
            var time = (fields[1].Trim(), fields[2].Trim());
            if (!cues.TryGetValue(time, out var cue)) cues[time] = cue = new StringBuilder();
            if (cue.Length > 0) cue.Append('\n');
            cue.Append(builder.ToString().Replace("\\N", "\n").Replace("\\n", "\n").Replace("\\h", " "));
        }
        return (cues.Values.Select(cue => cue.ToString()).ToList(), ClassifyEffects(hasEffects, advancedMoments.Count, signMoments.Count));
    }

    /// <summary>
    /// 动漫/电影特效 ASS 判定：包含足够数量的卡拉 OK、动画渐变/位移、向量绘图或定位排版屏幕字即判为完整特效；
    /// 仅有零星效果或普通淡入淡出则判为少量效果。
    /// </summary>
    private static AssEffects ClassifyEffects(bool hasEffects, int advancedCount, int signCount)
    {
        if (!hasEffects) return AssEffects.None;
        return advancedCount >= 8 || signCount >= 6 || (advancedCount + signCount) >= 10
            ? AssEffects.Full
            : AssEffects.Limited;
    }

    internal static IEnumerable<string> Srt(string text)
    {
        foreach (var block in BlankLine().Split(text))
        {
            var lines = block.Split('\n');
            var timestamp = Array.FindIndex(lines, line => line.Contains(" --> ", StringComparison.Ordinal));
            if (timestamp >= 0) yield return Markup().Replace(string.Join('\n', lines.Skip(timestamp + 1)), "");
        }
    }

    [GeneratedRegex(@"[\u3400-\u4dbf\u4e00-\u9fff]")] private static partial Regex Han();
    [GeneratedRegex(@"[\u3041-\u3096\u30a1-\u30fa\uff66-\uff9d]")] private static partial Regex Kana();
    [GeneratedRegex(@"[\uac00-\ud7a3\u1100-\u11ff\u3130-\u318f]")] private static partial Regex Hangul();
    [GeneratedRegex(@"[\u3041-\u3096\u30a1-\u30fa\uff66-\uff9d\uac00-\ud7a3]")] private static partial Regex NonChinese();
    [GeneratedRegex(@"\r?\n[\t ]*\r?\n")] private static partial Regex BlankLine();
    [GeneratedRegex(@"<[^>]*>|\{[^}]*\}")] private static partial Regex Markup();
    [GeneratedRegex(@"\{[^}]*\}")] private static partial Regex Override();
    [GeneratedRegex(@"\\p\s*(\d+)")] private static partial Regex Drawing();
    [GeneratedRegex(@"\\(?:t|move)\s*\(|\\(?:p\s*0*[1-9]|(?:K|k[oft]?)\s*\d+)")] private static partial Regex AdvancedEffect();
    [GeneratedRegex(@"\\pos\s*\(")] private static partial Regex PositionTag();
    [GeneratedRegex(@"\\(?:i?clip|org)\s*\(|\\(?:fr[xyz]?|fa[xy])\s*-?\d")] private static partial Regex SignTransformTag();
    [GeneratedRegex(@"\\(?:fade|fad)\s*\(")] private static partial Regex Fade();
}
