using System.Globalization;
using System.Text;
using TopstToolkit.Core.Pipeline;
using TopstToolkit.Core.Projects;
using TopstToolkit.Engine.Helpers;

namespace TopstToolkit.Core.Export;

/// <summary>
/// The example program in <c>onnxruntime\</c> of a package (design §11 "ONNX Runtime으로 쓰기"): it runs the exported
/// model on the board with the check picture, prints the outputs and says whether they are what the PC computed.
/// It is what a customer copies from, so it stays short; its texts are English like the app's other board scripts.
/// It uses ONNX Runtime's own functions only (<c>import onnxruntime as ort</c>): the one way the app shows, by the
/// user's decision of 2026-12-07. It names the provider and nothing else of it: the app's Python on the board registers
/// the provider's library when a program imports onnxruntime (the user's request of 2026-12-08, provider package 0.4.0).
/// </summary>
public static class OrtExample
{
    public const string FileName = "run_example.py";

    /// <summary>The Python package the board's NPU execution provider comes in: its library, and the install check.</summary>
    public const string HelperModule = "telechips_ndolphin_ep";

    /// <summary>The NPU execution provider, as ONNX Runtime knows it.</summary>
    public const string ProviderName = "TelechipsNDolphinExecutionProvider";

    /// <summary>What a board needs before the folder runs there, as one sentence for the screen and the README.</summary>
    public const string BoardNeeds = "보드에 ONNX Runtime과 NPU 실행 공급자가 있어야 해요.";

    /// <summary>What the app pads a picture with when the project keeps its proportions (engine/helpers/board_frames.py).</summary>
    public const string LetterboxFill = "(123, 116, 103)";

    /// <summary>
    /// The lines a program of the customer needs, as the export screen, the board page and the README show them: ONNX
    /// Runtime's own functions and the provider's name, nothing of ours. One CPU thread and errors only, as the example does.
    /// </summary>
    public static string Snippet(string modelFile, string inputName) => string.Join('\n',
        "import onnxruntime as ort",
        "",
        "options = ort.SessionOptions()",
        "options.intra_op_num_threads = 1",
        "options.log_severity_level = 3",
        "session = ort.InferenceSession(",
        $"    {Quoted(modelFile)}, sess_options=options,",
        $"    providers=[{Quoted(ProviderName)}])",
        $"outputs = session.run(None, {{{Quoted(inputName)}: image}})");

    /// <summary><c>[1, 640, 640, 3]</c>; empty for a shape the model file does not fix.</summary>
    public static string ShapeText(IReadOnlyList<int>? shape) =>
        shape is null ? "" : "[" + string.Join(", ", shape.Select(n => n.ToString(CultureInfo.InvariantCulture))) + "]";

    /// <summary>
    /// What the example of a model that gives boxes by itself (<see cref="ModelBoxes"/>) prints after the outputs: the
    /// objects in output number <paramref name="Output"/>, read in its <paramref name="Layout"/> with the project's
    /// thresholds (the user's request of 2026-12-09).
    /// </summary>
    public sealed record ObjectPrint(int Output, string Layout, double Conf, double Iou, int Classes);

    /// <summary>The objects the example prints for a model that gives boxes by itself: those of the first output they are in. Null otherwise.</summary>
    public static ObjectPrint? ObjectsOf(ModelBoxes? boxes, OrtModelReport report, double conf, double iou)
    {
        if (boxes is null)
            return null;
        for (var i = 0; i < report.Outputs.Count; i++)
            if (report.Outputs[i].Shape is { } shape && boxes.LayoutOf(shape) is { } layout)
                return new ObjectPrint(i, layout, conf, iou, boxes.Names.Count);
        return null;
    }

    /// <param name="report">What <c>ort_model.py</c> wrote: the names, the picture size and the outputs.</param>
    /// <param name="modelFile">File name of the model next to the script.</param>
    /// <param name="letterbox">The project pads pictures to a square before the resize.</param>
    /// <param name="topFive">Also print the five largest values of the first output (a classification model).</param>
    /// <param name="objects">Also print the objects the model found (<see cref="ObjectsOf"/>), with the names in <c>labels.txt</c>.</param>
    public static string Build(OrtModelReport report, string modelFile, string appVersion, bool letterbox, bool topFive, ObjectPrint? objects = null)
    {
        var input = report.Input is { Shape.Count: 4 } known ? known : throw new InvalidOperationException("the report has no picture input");
        var (height, width) = (input.Shape[1], input.Shape[2]);
        var inv = CultureInfo.InvariantCulture;
        // names go into the script's description as they are, but for the two characters that would end or bend it
        static string Plain(string name) => name.Replace('\\', '/').Replace('"', '\'');
        var names = report.Outputs.Select(o => o.Name.Length).Append(input.Name.Length).Max();
        var table = new StringBuilder();
        table.Append("    input   " + Plain(input.Name).PadRight(names) + "  uint8    " + ShapeText(input.Shape) + "  RGB\n");
        foreach (var o in report.Outputs)
            table.Append(("    output  " + Plain(o.Name).PadRight(names) + "  " + o.Type.PadRight(7) + "  " + ShapeText(o.Shape)).TrimEnd() + "\n");

        if (topFive)
            objects = null;
        var thresholds = objects is null ? ""
            : $"CONF = {objects.Conf.ToString("0.###", inv)}    # the score an object needs, 0 to 1\n" + (objects.Layout == ModelBoxes.YoloV8Layout
                ? $"IOU = {objects.Iou.ToString("0.###", inv)}     # of two boxes of one class that overlap by more, the weaker goes\n"
                : "");
        return Lines(Template)
            .Replace("@TABLE@\n", table.ToString())
            .Replace("@LABELS@\n", topFive || objects is not null ? $"LABELS = os.path.join(HERE, \"{OrtFiles.Labels}\")             # class names, one per line\n" : "")
            .Replace("@THRESHOLDS@\n", thresholds)
            .Replace("@FIND@\n", objects is null ? "" : Lines(objects.Layout == ModelBoxes.EndToEndLayout ? FindEndToEnd : FindYoloV8))
            .Replace("@TOP5@\n", topFive ? Lines(TopFive) : objects is not null ? Lines(PrintObjects).Replace("@OUTPUT@", objects.Output.ToString(inv)) : "")
            .Replace("@MODEL@", Quoted(modelFile))
            .Replace("@MODELNAME@", modelFile)
            .Replace("@INPUT@", Quoted(input.Name))
            .Replace("@WIDTH@", width.ToString(inv))
            .Replace("@HEIGHT@", height.ToString(inv))
            .Replace("@LETTERBOX@", letterbox ? "True" : "False")
            .Replace("@FILL@", LetterboxFill)
            .Replace("@SAMPLE@", OrtFiles.SampleInput)
            .Replace("@EXPECTED@", OrtFiles.SampleOutput)
            .Replace("@PROVIDER@", Quoted(ProviderName))
            .Replace("@VERSION@", appVersion);
    }

    /// <summary>A Python string literal: the name of a model's input is whatever its author typed.</summary>
    public static string Quoted(string value)
    {
        var b = new StringBuilder("\"");
        foreach (var rune in value.EnumerateRunes())
        {
            var code = rune.Value;
            if (code is '"' or '\\')
                b.Append('\\').Append((char)code);
            else if (code is >= ' ' and <= '~')
                b.Append((char)code);
            else if (code <= 0xFFFF)
                b.Append("\\u").Append(code.ToString("x4", CultureInfo.InvariantCulture));
            else
                b.Append("\\U").Append(code.ToString("x8", CultureInfo.InvariantCulture)); // one character, not two halves
        }
        return b.Append('"').ToString();
    }

    /// <summary>The script goes to Linux: its lines end in LF whatever this source file's do.</summary>
    private static string Lines(string text) => text.Replace("\r\n", "\n");

    private const string TopFive = """"

            scores = outputs[0].reshape(-1)
            names = [line.strip() for line in open(LABELS, encoding="utf-8")] if os.path.isfile(LABELS) else []
            for place, index in enumerate(np.argsort(-scores, kind="stable")[:5], 1):  # equal values: the lower class first
                print("top %d     : class %d  %.5g  %s" % (place, index, scores[index], names[index] if index < len(names) else ""))

        """";

    private const string PrintObjects = """"

            names = [line.strip() for line in open(LABELS, encoding="utf-8")] if os.path.isfile(LABELS) else []
            objects = find_objects(outputs[@OUTPUT@])
            print("objects   : %d with a score of %.0f%% or more, boxes in the %d x %d picture the model took" % (len(objects), CONF * 100, WIDTH, HEIGHT))
            for x1, y1, x2, y2, score, number in objects[:20]:
                name = names[number] if number < len(names) else "class %d" % number
                print("  %-16s %5.1f%%  x %4.0f - %4.0f  y %4.0f - %4.0f" % (name, score * 100, x1, x2, y1, y2))

        """";

    private const string FindEndToEnd = """"
        def find_objects(output):
            """The objects the model found, best first: (x1, y1, x2, y2, score, class) in the pixels of the picture it
            took. The output has a row per object (x1, y1, x2, y2, score, class): the model picked them itself, so only
            the score counts."""
            rows = output[0]
            rows = rows[rows[:, 4] >= CONF]
            rows = rows[np.argsort(-rows[:, 4], kind="stable")]
            return [(float(r[0]), float(r[1]), float(r[2]), float(r[3]), float(r[4]), int(round(float(r[5])))) for r in rows]



        """";

    private const string FindYoloV8 = """"
        def find_objects(output):
            """The objects in the model's output, best first: (x1, y1, x2, y2, score, class) in the pixels of the picture it
            took. The output has a column per place: centre x, centre y, width, height, then a score per class. Every score
            of CONF or more is a candidate; of the candidates of one class that overlap by more than IOU the best stays."""
            p = output[0]
            scores = p[4:]
            classes, places = np.nonzero(scores >= CONF)
            found = []
            for number in sorted(set(classes.tolist())):
                at = places[classes == number]
                cx, cy, w, h = p[0, at], p[1, at], p[2, at], p[3, at]
                boxes = np.stack([cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2], axis=1)
                values = scores[number, at]
                for k in keep_best(boxes, values):
                    x1, y1, x2, y2 = (float(v) for v in boxes[k])
                    found.append((x1, y1, x2, y2, float(values[k]), number))
            return sorted(found, key=lambda o: -o[4])


        def keep_best(boxes, scores):
            """The boxes that stay, best first: a box goes when a better one overlaps it by more than IOU."""
            order = np.argsort(-scores, kind="stable")
            area = np.maximum(boxes[:, 2] - boxes[:, 0], 0) * np.maximum(boxes[:, 3] - boxes[:, 1], 0)
            keep = []
            while order.size:
                best, order = order[0], order[1:]
                keep.append(int(best))
                w = np.minimum(boxes[best, 2], boxes[order, 2]) - np.maximum(boxes[best, 0], boxes[order, 0])
                h = np.minimum(boxes[best, 3], boxes[order, 3]) - np.maximum(boxes[best, 1], boxes[order, 1])
                inter = np.maximum(w, 0) * np.maximum(h, 0)
                order = order[inter <= IOU * (area[best] + area[order] - inter)]
            return keep



        """";

    private const string Template = """"
        #!/usr/bin/env python3
        """Runs @MODELNAME@ with ONNX Runtime on a TOPST AI-G board. The NPU runs the front of the model and the CPU
        what is behind the NPU's outputs; the result is what the original model gives.

            python3 run_example.py                the check picture that came with the model (@SAMPLE@)
            python3 run_example.py picture.jpg    a picture of your own (needs pillow on the board)
            python3 run_example.py picture.bin    @WIDTH@ x @HEIGHT@ RGB bytes of your own

        Where the board had a Python of its own, the one TOPST Toolkit installed is python3.12: python3.12 run_example.py

        The model takes the picture as it is. Do not normalize it: that is part of the model.

        @TABLE@

        Written by TOPST Toolkit @VERSION@. The board needs ONNX Runtime with the Telechips NPU execution provider: TOPST
        Toolkit installs both (board page, utilities), and its Python makes ONNX Runtime know the provider, so a program
        only names it.
        """
        import os
        import sys
        import time

        import numpy as np
        import onnxruntime as ort

        HERE = os.path.dirname(os.path.abspath(__file__))
        MODEL = os.path.join(HERE, @MODEL@)
        INPUT = @INPUT@
        WIDTH, HEIGHT = @WIDTH@, @HEIGHT@
        LETTERBOX = @LETTERBOX@  # True: a picture keeps its proportions, it is padded to a square before the resize
        SAMPLE = os.path.join(HERE, "@SAMPLE@")       # the check picture: WIDTH x HEIGHT RGB bytes
        EXPECTED = os.path.join(HERE, "@EXPECTED@")    # what the PC computed for the check picture
        @LABELS@
        @THRESHOLDS@
        TOLERANCE = 1e-3
        PROVIDER = @PROVIDER@      # the NPU, as ONNX Runtime knows it


        def open_model():
            """The model as an onnxruntime.InferenceSession: the NPU runs its front, the CPU the rest."""
            options = ort.SessionOptions()
            options.intra_op_num_threads = 1     # CPU threads for what is behind the NPU's outputs
            options.log_severity_level = 3       # errors only
            # the other NPU: providers=[(PROVIDER, {"npu": "1"})]
            return ort.InferenceSession(MODEL, sess_options=options, providers=[PROVIDER])


        def read_picture(path):
            """A file as the model's input: uint8, [1, HEIGHT, WIDTH, 3], RGB."""
            if path.lower().endswith(".bin"):
                return np.fromfile(path, dtype=np.uint8).reshape(1, HEIGHT, WIDTH, 3)
            from PIL import Image, ImageOps          # pillow
            picture = Image.open(path).convert("RGB")
            if LETTERBOX and picture.width != picture.height:
                # pad to a square first, as TOPST Toolkit does, so that nothing is stretched
                side = max(picture.size)
                wide, tall = side - picture.width, side - picture.height
                picture = ImageOps.expand(picture, (wide // 2, tall // 2, wide - wide // 2, tall - tall // 2), fill=@FILL@)
            return np.asarray(picture.resize((WIDTH, HEIGHT), Image.BILINEAR), dtype=np.uint8)[np.newaxis]


        @FIND@
        def main():
            if len(sys.argv) < 2 and not os.path.isfile(SAMPLE):
                sys.exit("give a picture: python3 run_example.py picture.jpg")
            path = sys.argv[1] if len(sys.argv) > 1 else SAMPLE
            image = read_picture(path)

            if PROVIDER not in ort.get_available_providers():
                sys.exit("ONNX Runtime here does not know %s: install or update it with TOPST Toolkit (board page, utilities)" % PROVIDER)
            session = open_model()
            outputs = session.run(None, {INPUT: image})

            print("model     : %s" % os.path.basename(MODEL))
            print("picture   : %s" % os.path.basename(path))
            for about, value in zip(session.get_outputs(), outputs):
                first = " ".join("%.5g" % v for v in value.reshape(-1)[:6])
                print("output    : %s %s %s  first values: %s" % (about.name, value.dtype, list(value.shape), first))
        @TOP5@

            started = time.perf_counter()
            session.run(None, {INPUT: image})
            print("time      : %.1f ms for one more run" % ((time.perf_counter() - started) * 1e3))

            if len(sys.argv) < 2 and os.path.isfile(EXPECTED):
                return compare(outputs, np.load(EXPECTED))
            return 0


        def compare(outputs, expected):
            """Says whether the board computed for the check picture what the PC computed. 0 = it did."""
            different = 0
            for index, value in enumerate(outputs):
                want = expected["output_%d" % index]
                if value.shape != want.shape:
                    print("DIFFERENT : output %d has the shape %s, the PC's has %s" % (index, list(value.shape), list(want.shape)))
                    different += 1
                    continue
                distance = np.abs(value.astype(np.float64) - want.astype(np.float64))
                off = ~((distance <= TOLERANCE * (1.0 + np.abs(want))) | (value == want))
                largest = float(np.nanmax(distance)) if distance.size else 0.0
                if off.any():
                    different += 1
                    print("DIFFERENT : output %d: %d of %d values off, largest difference %.3g" % (index, int(off.sum()), value.size, largest))
                else:
                    print("same      : output %d: %d values, largest difference %.3g" % (index, value.size, largest))
            print("RESULT    : %s" % ("%d DIFFERENT from what the PC computed" % different if different else "the same as the PC computed"))
            return 1 if different else 0


        if __name__ == "__main__":
            sys.exit(main())

        """";
}
