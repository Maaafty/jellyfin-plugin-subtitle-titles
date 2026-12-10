using System.Globalization;
using System.Runtime.InteropServices;

namespace Jellyfin.Plugin.MaftySubtitleTitles;

internal readonly record struct BitmapLine(double Confidence, string Text);
internal readonly record struct BitmapImage(int Segment, BitmapLine[] Lines);
internal readonly record struct BitmapSampleResult(BitmapImage[] Images, AssEffects Effects);

internal sealed class BundledTools(string pluginDirectory)
{
    private const string BitmapModels = "ppocrv5";
    private readonly string _root = Path.Combine(pluginDirectory, "runtime", RuntimeFolder() ?? "linux-x64");

    internal static string? RuntimeFolder() => RuntimeFolderFor(OperatingSystem.IsLinux(), RuntimeInformation.ProcessArchitecture);

    internal static string? RuntimeFolderFor(bool isLinux, Architecture architecture)
    {
        if (!isLinux) return null;
        return architecture switch
        {
            Architecture.X64 => "linux-x64",
            Architecture.Arm64 => "linux-arm64",
            _ => null,
        };
    }

    internal bool Available => RuntimeFolder() is not null
        && File.Exists(Path.Combine(_root, "bin", "opencc"))
        && File.Exists(Path.Combine(_root, "opencc", "s2t.json"))
        && File.Exists(Path.Combine(_root, "opencc", "t2s.json"))
        && File.Exists(Path.Combine(_root, "bin", "fasttext"))
        && File.Exists(Path.Combine(_root, "lid.176.ftz"));

    internal bool BitmapAvailable => Available && File.Exists(Path.Combine(_root, "bin", "bitmap-ocr"))
        && HasBitmapModels(BitmapModels);

    internal bool BitmapBestModelsAvailable => false;

    internal Task<string> Convert(string config, string input, CancellationToken ct) =>
        Run("opencc", ["-c", Path.Combine(_root, "opencc", config), "-i", input], ct);

    internal Task<string> PredictLanguages(string input, CancellationToken ct) =>
        Run("fasttext", ["predict-prob", Path.Combine(_root, "lid.176.ftz"), input, "1"], ct);

    internal Task<BitmapSampleResult> ReadBitmap(string path, int index, double seconds, CancellationToken ct)
    {
        var track = index.ToString(CultureInfo.InvariantCulture);
        var duration = seconds.ToString(CultureInfo.InvariantCulture);
        var models = Path.Combine(_root, BitmapModels);
        return RunBitmap([path, track, duration, models], ct);
    }

    internal Task<BitmapSampleResult> ReadDiscBitmap(string path, int playlist, int pid, double seconds, CancellationToken ct)
    {
        var title = playlist.ToString(CultureInfo.InvariantCulture);
        var track = pid.ToString(CultureInfo.InvariantCulture);
        var duration = seconds.ToString(CultureInfo.InvariantCulture);
        var models = Path.Combine(_root, BitmapModels);
        return RunBitmap(["--bluray", path, title, track, duration, models], ct);
    }

    internal static BitmapSampleResult ParseBitmap(string output)
    {
        var remaining = output.AsSpan();
        var images = new List<BitmapImage>();
        var lines = new List<BitmapLine>();
        var effects = AssEffects.None;
        while (!remaining.IsEmpty)
        {
            int end = remaining.IndexOf('\f');
            var block = (end < 0 ? remaining : remaining[..end]).Trim();
            remaining = end < 0 ? default : remaining[(end + 1)..];
            if (block.IsEmpty) continue;
            if (block.SequenceEqual("#effects:full"))
            {
                effects = AssEffects.Full;
                continue;
            }
            int newline = block.IndexOf('\n');
            if (newline < 0 || !int.TryParse(block[..newline].TrimEnd('\r'), NumberStyles.None,
                CultureInfo.InvariantCulture, out var segment))
                throw new InvalidDataException("Invalid bitmap OCR segment header.");
            block = block[(newline + 1)..];
            while (!block.IsEmpty)
            {
                newline = block.IndexOf('\n');
                var line = (newline < 0 ? block : block[..newline]).TrimEnd('\r');
                block = newline < 0 ? default : block[(newline + 1)..];
                int tab = line.IndexOf('\t');
                if (tab <= 0 || tab == line.Length - 1
                    || !double.TryParse(line[..tab], NumberStyles.Float, CultureInfo.InvariantCulture, out var confidence)
                    || !(confidence is >= 0 and <= 100))
                    throw new InvalidDataException("Invalid bitmap OCR text line.");
                lines.Add(new BitmapLine(confidence, line[(tab + 1)..].ToString()));
            }
            images.Add(new BitmapImage(segment, lines.ToArray()));
            lines.Clear();
        }
        return new(images.ToArray(), effects);
    }

    private async Task<BitmapSampleResult> RunBitmap(string[] args, CancellationToken ct)
    {
        var output = await Tool.Run(Executable("bitmap-ocr"), args, ct, TimeSpan.FromSeconds(90),
            Path.Combine(_root, "lib")).ConfigureAwait(false);
        return ParseBitmap(output);
    }

    private bool HasBitmapModels(string modelDirectory)
    {
        var directory = Path.Combine(_root, modelDirectory);
        return File.Exists(Path.Combine(directory, "ch_PP-OCRv5_det_mobile.onnx"))
            && File.Exists(Path.Combine(directory, "ch_PP-OCRv5_rec_mobile.onnx"));
    }

    private Task<string> Run(string program, string[] args, CancellationToken ct)
        => Tool.Run(Executable(program), args, ct, TimeSpan.FromSeconds(30), Path.Combine(_root, "lib"));

    private string Executable(string program)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Subtitle tools require a Unix runtime.");
        var binary = Path.Combine(_root, "bin", program);
        // Jellyfin's ZIP extractor does not preserve the Unix executable bit.
        var mode = File.GetUnixFileMode(binary);
        if ((mode & UnixFileMode.UserExecute) == 0) File.SetUnixFileMode(binary, mode | UnixFileMode.UserExecute);
        return binary;
    }
}
