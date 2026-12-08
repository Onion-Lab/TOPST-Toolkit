using System.Globalization;

namespace TopstToolkit.Core.Projects;

/// <summary>
/// The times on the "실행 방법" card of 1 모델 (docs/mockups/mockup-run-way.html): what the part of the model the NPU
/// does not run costs on the board with 기본. Estimates, said as such ("약 …"); the NPU's own time is added only when it
/// is known (after a build). ONNX Runtime gets no time anywhere in the app, only <see cref="NoEstimate"/> (the user's
/// decision of 2026-12-08).
/// </summary>
public static class RunWayTimes
{
    /// <summary>The app's YOLOv8 box maths on the board for yolov8m, 8400 anchors × 144 channels (measured 2026-11-22).</summary>
    private const double FastYoloMs = 0.43;
    private const double FastYoloWork = 8400.0 * 144;

    /// <summary>
    /// The app's fast YOLOv8 box maths (기본) for this model: it grows with anchors × channels. Null when the input size
    /// is not known.
    /// </summary>
    public static double? FastYolo(ProjectModel model, int? numClass)
    {
        if (model.Facts?.Inputs.FirstOrDefault()?.Shape is not { Count: 4 } shape
            || !int.TryParse(shape[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)
            || !int.TryParse(shape[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var w)
            || h <= 0 || w <= 0)
            return null;
        var anchors = h * (double)w * 21 / 1024; // strides 8, 16 and 32: 640×640 gives 8400
        var channels = 64 + Math.Max(1, numClass ?? 80);
        return FastYoloMs * anchors * channels / FastYoloWork;
    }

    /// <summary>
    /// What the app says instead of a time where a model runs with ONNX Runtime (the user's decision of 2026-12-08: no
    /// estimated time and no FPS for that way). The NPU's part could be estimated, but how long ONNX Runtime takes on the
    /// board's CPU depends on the board and on ONNX Runtime itself; only a run on the board tells.
    /// </summary>
    public const string NoEstimate = "ONNX Runtime은 특성상 실행 시간을 미리 추정할 수 없어요.";

    /// <summary>In the place of a time: "실행 시간 · 미리 추정할 수 없어요", the big line of 5 결과 and 6 성능.</summary>
    public const string NoEstimateValue = "미리 추정할 수 없어요";

    /// <summary>Under <see cref="NoEstimateValue"/>: why, and what tells the time instead.</summary>
    public const string NoEstimateWhy = "ONNX Runtime은 특성상 보드에서 돌려 봐야 알 수 있어요";

    /// <summary>
    /// The project runs with ONNX Runtime: the app shows no estimated time for it, only <see cref="NoEstimate"/>. A split
    /// model is one before the user's yes too: it has no other way.
    /// </summary>
    public static bool NotEstimated(ProjectFile project) => NotEstimated(project.Model);

    /// <inheritdoc cref="NotEstimated(ProjectFile)"/>
    public static bool NotEstimated(ProjectModel? model) => RunWays.Of(model) == RunWays.Ort || model is not null && RunWays.IsSplit(model);

    // the perf stage of 4 빌드 for such a project: it still runs (6 성능 shows the NPU part's memory and work, and the
    // NPU time is kept for when the project goes back to 기본), but says no time
    public const string PerfStageName = "성능 정보";
    public const string PerfStageIdle = "NPU 부분의 메모리와 계산량";
    public const string PerfStageRunning = "NPU 부분의 메모리와 계산량 계산";
    public const string PerfStageDone = "메모리와 계산량 · 실행 시간은 미리 추정할 수 없어요";

    /// <summary>A space a line does not break at: "약 0.4 ms" stays on one line.</summary>
    public const char Glue = '\u00A0';

    /// <summary>"약 0.4 ms", "약 6 ms", "약 88 ms", "약 120 ms", "약 0.9초", "약 1.8초" (with <see cref="Glue"/> for the spaces).</summary>
    public static string Say(double ms) => "약" + Glue + Bare(ms);

    /// <summary><see cref="Say"/> without "약".</summary>
    public static string Bare(double ms)
    {
        var c = CultureInfo.InvariantCulture;
        if (ms >= 500)
            return (ms / 1000).ToString("0.0", c) + "초";
        if (ms >= 100)
            return (Math.Round(ms / 10) * 10).ToString("0", c) + Glue + "ms";
        if (ms >= 1)
            return Math.Round(ms).ToString("0", c) + Glue + "ms";
        return Math.Max(0.1, ms).ToString("0.0", c) + Glue + "ms";
    }
}
