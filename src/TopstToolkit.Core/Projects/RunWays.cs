namespace TopstToolkit.Core.Projects;

/// <summary>
/// The two ways a model runs on the board, and which one the app recommends (design §11, 2026-12-08,
/// docs/mockups/mockup-run-way.html):
/// <list type="bullet">
/// <item>기본 (<see cref="Basic"/>): the compiled network with board code — the toolkit's, the app's fast box maths, or C
/// made from the part behind the cut — run by tcnnapp or the app's runner. Nothing to install on the board.</item>
/// <item>ONNX Runtime (<see cref="Ort"/>): one model file; the NPU part runs through the execution provider and the rest of
/// the model, unchanged, on the board's CPU. Needs the model as an ONNX file and ONNX Runtime on the board.</item>
/// </list>
/// A model whose operators that cannot run sit in the middle (check outcome <c>split</c>) runs only with ONNX Runtime:
/// the user says yes to that before the next steps open (<see cref="ProjectModel.NeedsWay"/>).
/// </summary>
public static class RunWays
{
    public const string Basic = "basic";
    public const string Ort = "ort";

    /// <summary>The NPU part of a split model: the rest of the model needs ONNX Runtime.</summary>
    public static bool IsSplit(ProjectModel model) => model.Check is { Outcome: "split" } || model.Cut is { Split: true };

    /// <summary>
    /// The check found the model split, but the model the build would compile is not its NPU part: a model brought in
    /// whole and found split later by [다시 점검] (a project from before the split was found; the build then handed the
    /// toolkit the whole model, which it cannot read — the user's yolo26n, 2026-12-08), or a check that moved the split.
    /// <see cref="ModelImporter.CutSplitAsync"/> cuts the part ([ONNX Runtime으로 진행]; [다시 점검] does it right away),
    /// and until then the model does not go on (<see cref="ProjectModel.NeedsWay"/>). A cut the user made on the graph stays
    /// the user's.
    /// </summary>
    public static bool NeedsSplitCut(ProjectModel model) =>
        model.Check is { Outcome: "split", Proposal: { Kind: "split", Nodes.Count: > 0 } proposal }
        && model.Cut is not { By: "user" }
        && !(model.Cut is { Split: true } cut && cut.Nodes.ToHashSet(StringComparer.Ordinal).SetEquals(proposal.Nodes));

    public static bool CanBasic(ProjectModel model) => !IsSplit(model) && !model.IsBlocked;

    /// <summary>An ONNX model whose NPU part is settled: everything runs, the cut is made, or the split was found.</summary>
    public static bool CanOrt(ProjectModel model) =>
        model.Format == "onnx" && !model.IsBlocked && !model.NeedsCut && model.Check is { Outcome: "clean" or "tail" or "split" };

    /// <summary>The model step shows the choice: ONNX Runtime is possible (and 기본 is, or the model is split).</summary>
    public static bool Offered(ProjectModel model) => CanOrt(model);

    /// <summary>
    /// 기본 when it runs the whole model: everything on the NPU, a known head whose box maths the app's code does much
    /// faster, or a part behind the cut that can become C. ONNX Runtime when only it gives the model's own outputs: a split
    /// model, or a part behind the cut with operators the board code cannot do. Null when neither runs the model.
    /// </summary>
    public static string? Recommended(ProjectModel model)
    {
        if (!CanBasic(model))
            return CanOrt(model) ? Ort : null;
        if (CanOrt(model) && model.Cut is { Decoder: null, BoardCodeGaps.Count: > 0 })
            return Ort;
        return Basic;
    }

    /// <summary>
    /// The way the project runs now: the user's pick while it fits the model, otherwise the recommendation. A split model
    /// has none until the user said yes to ONNX Runtime and its NPU part is cut (<see cref="NeedsSplitCut"/>).
    /// </summary>
    public static string? Of(ProjectModel? model)
    {
        if (model is null)
            return null;
        if (model.RunWay == Ort && CanOrt(model) && !NeedsSplitCut(model))
            return Ort;
        if (model.RunWay == Basic && CanBasic(model))
            return Basic;
        return IsSplit(model) ? null : Recommended(model);
    }

    /// <summary>The name on the screens: "기본" or "ONNX Runtime".</summary>
    public static string Name(string? way) => way == Ort ? "ONNX Runtime" : "기본";
}
