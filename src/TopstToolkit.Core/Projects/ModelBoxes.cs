using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TopstToolkit.Engine.Parsing;

namespace TopstToolkit.Core.Projects;

/// <summary>One box a model found, in the pixels of the model's input; <paramref name="Class"/> counts from 0.</summary>
public readonly record struct FoundBox(double X1, double Y1, double X2, double Y2, double Score, int Class);

/// <summary>
/// The boxes a model gives by itself (design §11, the user's request of 2026-12-09): an Ultralytics detection model says
/// so in its file's metadata (task "detect" and the class names). In a project of kind "기타" — a model split between the
/// NPU and the CPU, or one cut without a box decoder — ONNX Runtime gives the original model's outputs, and these are
/// boxes: the board's program (<c>ort_serve.py</c>), 5 결과 and the export's example read them. The part the toolkit
/// builds (the NPU's) does not change, so a project needs neither a new import nor a new build.
/// <para>Two layouts, told apart by the shape of the output:</para>
/// <list type="bullet">
/// <item>end to end, <c>[1, boxes, 6]</c>: x1, y1, x2, y2, the score and the class — the model picked the boxes itself
/// (YOLO26, YOLOv10, exports with <c>nms=True</c>); only the score threshold applies;</item>
/// <item>YOLOv8, <c>[1, 4 + classes, cells]</c>: centre x, centre y, width, height and a score per class (YOLOv8, YOLO11 …):
/// the threshold, then of the boxes of one class that overlap by more than the overlap limit the best stays.</item>
/// </list>
/// Coordinates are pixels of the model's input; values that all lie within ±2 are taken as fractions of it.
/// </summary>
/// <param name="Names">The class names of the model file, in class order (English, as the model's author wrote them).</param>
/// <param name="EndToEnd">The metadata says the model picks its boxes itself (<c>end2end</c>, or <c>nms</c> in its export arguments).</param>
public sealed partial record ModelBoxes(IReadOnlyList<string> Names, bool EndToEnd)
{
    public const string EndToEndLayout = "end2end";
    public const string YoloV8Layout = "yolo-v8";

    /// <summary>Candidates kept per output before the overlap filter, the best ones: as the board's program.</summary>
    public const int MaxCandidates = 4000;

    /// <summary>Boxes reported per picture at most, as the board's program and the runner.</summary>
    public const int MaxReported = 1000;

    /// <summary>
    /// The boxes of a project's model: an ONNX model of kind "기타" whose file is an Ultralytics detection model. Null for
    /// every other project — those of kind 물체 찾기 or 분류 read their outputs as they always did.
    /// </summary>
    public static ModelBoxes? Of(ProjectStore store, ProjectFile project)
    {
        if (project.Model is not { Format: "onnx" } model || project.Task is "class" or "obj")
            return null;
        // the file as it came in has the metadata; the staged one (the NPU's part) may not
        foreach (var relative in new[] { model.Original, model.Staged })
            if (relative is { Length: > 0 } && FromFile(store.ToAbsolute(project, relative)) is { } boxes)
                return boxes;
        return null;
    }

    /// <summary>
    /// The kind a project shows (the header, the project list): "객체 검출 · Ultralytics" for one of kind 기타 that runs with
    /// ONNX Runtime and whose model gives boxes by itself, the kind of its settings otherwise.
    /// </summary>
    public static string KindText(ProjectStore store, ProjectFile project) =>
        RunWays.Of(project.Model) == RunWays.Ort && Of(store, project) is not null
            ? "객체 검출 · Ultralytics"
            : TopstToolkit.Core.Presets.PresetCatalog.DescribeKind(project.Task, project.Preset);

    /// <summary>What an ONNX file says of its boxes; null when it is no Ultralytics detection model whose outputs read.</summary>
    public static ModelBoxes? FromFile(string path) => FromOnnx(OnnxMetadata.Read(path));

    /// <summary>The rule on the file's metadata (<see cref="FromMetadata"/>), and an output the boxes are in, sizes fixed.</summary>
    public static ModelBoxes? FromOnnx(OnnxMetadata onnx) =>
        FromMetadata(onnx.Props) is { } boxes && onnx.Outputs.Any(o => o.FixedShape is { } shape && boxes.LayoutOf(shape) is not null) ? boxes : null;

    /// <summary>The rule on the file's metadata: author or description Ultralytics, task "detect", names that read.</summary>
    public static ModelBoxes? FromMetadata(IReadOnlyDictionary<string, string> props)
    {
        if (!props.TryGetValue("task", out var task) || !string.Equals(task.Trim(), "detect", StringComparison.OrdinalIgnoreCase))
            return null;
        static bool Says(IReadOnlyDictionary<string, string> p, string key) =>
            p.TryGetValue(key, out var value) && value.Contains("Ultralytics", StringComparison.OrdinalIgnoreCase);
        if (!Says(props, "author") && !Says(props, "description"))
            return null;
        if (!props.TryGetValue("names", out var text) || ParseNames(text) is not { Count: > 0 } names)
            return null;
        var endToEnd = props.TryGetValue("end2end", out var e2e) && e2e.Trim() == "True"
                       || props.TryGetValue("args", out var args) && NmsOn().IsMatch(args);
        return new ModelBoxes(names, endToEnd);
    }

    /// <summary>
    /// The names of Ultralytics' metadata: Python's text of a dict (<c>{0: 'person', 1: "teddy's bear"}</c>), counted from
    /// 0 without a gap, or of a list. Null when it is neither.
    /// </summary>
    public static IReadOnlyList<string>? ParseNames(string text)
    {
        text = text.Trim();
        if (text.StartsWith('{'))
        {
            var byKey = new SortedDictionary<int, string>();
            foreach (Match m in DictEntry().Matches(text))
            {
                if (!int.TryParse(m.Groups["key"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var key) || !byKey.TryAdd(key, Unescape(m.Groups["s"].Success ? m.Groups["s"].Value : m.Groups["d"].Value)))
                    return null;
            }
            if (byKey.Count == 0 || byKey.Keys.First() != 0 || byKey.Keys.Last() != byKey.Count - 1)
                return null;
            return byKey.Values.ToList();
        }
        if (text.StartsWith('['))
        {
            var names = ListEntry().Matches(text).Select(m => Unescape(m.Groups["s"].Success ? m.Groups["s"].Value : m.Groups["d"].Value)).ToList();
            return names.Count > 0 ? names : null;
        }
        return null;
    }

    /// <summary>"end2end", "yolo-v8", or null for an output these boxes are not in.</summary>
    public string? LayoutOf(IReadOnlyList<int> shape)
    {
        if (shape.Count != 3 || shape[0] != 1)
            return null;
        var (rows, columns) = (shape[1], shape[2]);
        if (rows == 4 + Names.Count && columns > rows)
            return YoloV8Layout;
        return columns == 6 && rows >= 1 ? EndToEndLayout : null;
    }

    /// <summary>
    /// The boxes in one output of the model (float32 values in the order of <paramref name="shape"/>), in the pixels of
    /// the model's input (<paramref name="width"/> x <paramref name="height"/>), best first. Empty for an output these
    /// boxes are not in.
    /// </summary>
    public IReadOnlyList<FoundBox> Find(ReadOnlySpan<float> values, IReadOnlyList<int> shape, int width, int height, double conf, double iou)
    {
        var layout = LayoutOf(shape);
        if (layout is null || values.Length < (long)shape[1] * shape[2])
            return [];
        return layout == EndToEndLayout ? FindEndToEnd(values, shape[1], width, height, conf) : FindYoloV8(values, shape[2], width, height, conf, iou);
    }

    private static List<FoundBox> FindEndToEnd(ReadOnlySpan<float> values, int rows, int width, int height, double conf)
    {
        var far = 0.0;
        for (var r = 0; r < rows; r++)
            for (var k = 0; k < 4; k++)
                far = Math.Max(far, Math.Abs(values[r * 6 + k]));
        var (sx, sy) = far > 2.0 ? (1.0, 1.0) : ((double)width, (double)height);
        var found = new List<FoundBox>();
        for (var r = 0; r < rows; r++)
        {
            var row = values.Slice(r * 6, 6);
            double score = row[4], number = row[5];
            if (!(score >= conf) || !double.IsFinite(number) || number < 0)
                continue;
            found.Add(new FoundBox(row[0] * sx, row[1] * sy, row[2] * sx, row[3] * sy, score, (int)Math.Round(number)));
        }
        return found.OrderByDescending(b => b.Score).Take(MaxReported).ToList();
    }

    private List<FoundBox> FindYoloV8(ReadOnlySpan<float> values, int cells, int width, int height, double conf, double iou)
    {
        var far = 0.0;
        for (var k = 0; k < 4 * cells; k++)
            far = Math.Max(far, Math.Abs(values[k]));
        var (sx, sy) = far > 2.0 ? (1.0, 1.0) : ((double)width, (double)height);
        var candidates = new List<FoundBox>();
        for (var c = 0; c < Names.Count; c++)
        {
            var scores = values.Slice((4 + c) * cells, cells);
            for (var cell = 0; cell < cells; cell++)
            {
                double score = scores[cell];
                if (!(score >= conf))
                    continue;
                double cx = values[cell], cy = values[cells + cell], w = values[2 * cells + cell], h = values[3 * cells + cell];
                candidates.Add(new FoundBox((cx - w / 2) * sx, (cy - h / 2) * sy, (cx + w / 2) * sx, (cy + h / 2) * sy, score, c));
            }
        }
        if (candidates.Count > MaxCandidates)
            candidates = candidates.OrderByDescending(b => b.Score).Take(MaxCandidates).ToList();
        var kept = new List<FoundBox>();
        foreach (var sameClass in candidates.GroupBy(b => b.Class))
            kept.AddRange(KeepBest(sameClass.OrderByDescending(b => b.Score).ToList(), iou));
        return kept.OrderByDescending(b => b.Score).Take(MaxReported).ToList();
    }

    /// <summary>
    /// The boxes in what the PC computed behind the NPU for one check picture (<c>out\tail\pc\&lt;picture&gt;\</c>, written by
    /// <c>eval_tail.py</c>): those of the first output they are in, in the pixels of the model's input. Null when no
    /// output has them or its file is not there.
    /// </summary>
    /// <param name="picture">The name of the picture's result or dump folder.</param>
    public IReadOnlyList<FoundBox>? FindInTail(string tailDir, string picture, int width, int height, double conf, double iou)
    {
        if (TopstToolkit.Core.Pipeline.TailFiles.RunFor(tailDir, picture) is not { } run)
            return null;
        foreach (var output in run.Outputs.OrderBy(o => o.Index))
        {
            if (LayoutOf(output.Shape) is null)
                continue;
            // the folder as it is now (a workspace can move), the path the helper wrote otherwise
            var file = Path.Combine(TopstToolkit.Core.Pipeline.TailFiles.PcFolder(tailDir, picture), output.Index.ToString(CultureInfo.InvariantCulture) + ".bin");
            if (!File.Exists(file))
                file = output.File ?? "";
            byte[] bytes;
            try
            {
                if (!File.Exists(file))
                    continue;
                bytes = File.ReadAllBytes(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            if (bytes.Length != output.Shape.Aggregate(4L, (size, d) => size * d))
                continue;                                   // not the float32 values of that shape
            return Find(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes), output.Shape, width, height, conf, iou);
        }
        return null;
    }

    /// <summary>The width and height of the model's picture input, [1, 3, h, w] or [1, h, w, 3]; null when the facts do not fix it.</summary>
    public static (int Width, int Height)? InputSizeOf(ModelFacts? facts)
    {
        if (facts?.Inputs.FirstOrDefault()?.Shape is not { Count: 4 } shape)
            return null;
        int D(int k) => int.TryParse(shape[k], NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0;
        if (D(1) == 3 && D(2) > 0 && D(3) > 0)
            return (D(3), D(2));
        if (D(3) == 3 && D(1) > 0 && D(2) > 0)
            return (D(2), D(1));
        return null;
    }

    /// <summary>Of boxes sorted best first: a box goes when a better one that stays overlaps it by more than <paramref name="limit"/>.</summary>
    private static IEnumerable<FoundBox> KeepBest(List<FoundBox> boxes, double limit)
    {
        var kept = new List<FoundBox>();
        foreach (var box in boxes)
            if (kept.All(better => Overlap(better, box) <= limit))
                kept.Add(box);
        return kept;
    }

    /// <summary>Intersection over union, as the board's program computes it (no negative sizes).</summary>
    public static double Overlap(FoundBox a, FoundBox b)
    {
        var w = Math.Max(Math.Min(a.X2, b.X2) - Math.Max(a.X1, b.X1), 0);
        var h = Math.Max(Math.Min(a.Y2, b.Y2) - Math.Max(a.Y1, b.Y1), 0);
        var inter = w * h;
        var union = Math.Max(a.X2 - a.X1, 0) * Math.Max(a.Y2 - a.Y1, 0) + Math.Max(b.X2 - b.X1, 0) * Math.Max(b.Y2 - b.Y1, 0) - inter;
        return union <= 0 ? 0 : inter / union;
    }

    /// <summary>
    /// A box of the model's input in the pixels of the picture it came from, clamped to the picture: the resize undone,
    /// and with <paramref name="letterbox"/> the padding to a square too (engine/helpers/board_frames.py, the toolkit's
    /// simulator: centred, the left and the top get the smaller half).
    /// </summary>
    public static FoundBox ToPicture(FoundBox box, int width, int height, int pictureWidth, int pictureHeight, bool letterbox)
    {
        int padLeft = 0, padTop = 0, padRight = 0, padBottom = 0;
        if (letterbox && pictureWidth != pictureHeight)
        {
            var side = Math.Max(pictureWidth, pictureHeight);
            int wide = side - pictureWidth, tall = side - pictureHeight;
            (padLeft, padTop) = (wide / 2, tall / 2);
            (padRight, padBottom) = (wide - padLeft, tall - padTop);
        }
        var sx = (double)(pictureWidth + padLeft + padRight) / Math.Max(1, width);
        var sy = (double)(pictureHeight + padTop + padBottom) / Math.Max(1, height);
        double X(double v) => Math.Clamp(v * sx - padLeft, 0, pictureWidth);
        double Y(double v) => Math.Clamp(v * sy - padTop, 0, pictureHeight);
        return box with { X1 = X(box.X1), Y1 = Y(box.Y1), X2 = X(box.X2), Y2 = Y(box.Y2) };
    }

    private static string Unescape(string text)
    {
        if (!text.Contains('\\'))
            return text;
        var b = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\' || i + 1 == text.Length)
            {
                b.Append(text[i]);
                continue;
            }
            var next = text[++i];
            int digits = next switch { 'x' => 2, 'u' => 4, 'U' => 8, _ => 0 };
            if (digits > 0 && i + digits < text.Length
                && int.TryParse(text.AsSpan(i + 1, digits), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code) && code is >= 0 and <= 0x10FFFF)
            {
                b.Append(char.ConvertFromUtf32(code is >= 0xD800 and <= 0xDFFF ? 0xFFFD : code));
                i += digits;
                continue;
            }
            b.Append(next switch { 'n' => '\n', 't' => '\t', 'r' => '\r', _ => next });
        }
        return b.ToString();
    }

    [GeneratedRegex("""(?<key>\d+)\s*:\s*(?:'(?<s>(?:[^'\\]|\\.)*)'|"(?<d>(?:[^"\\]|\\.)*)")""")]
    private static partial Regex DictEntry();

    [GeneratedRegex(@"'(?<s>(?:[^'\\]|\\.)*)'|""(?<d>(?:[^""\\]|\\.)*)""")]
    private static partial Regex ListEntry();

    [GeneratedRegex("""['"]nms['"]\s*:\s*True""")]
    private static partial Regex NmsOn();
}
