using System.Text.Json;
using TopstToolkit.Core.Pipeline;
using TopstToolkit.Core.Presets;
using TopstToolkit.Core.Workspace;
using TopstToolkit.Engine.Errors;
using TopstToolkit.Engine.Helpers;
using TopstToolkit.Engine.Parsing;

namespace TopstToolkit.Core.Projects;

/// <param name="Guess">Family guess, already applied to the project.</param>
/// <param name="Companion">The extra file found next to the model (grid .bin, .anchor, .weights), staged path.</param>
/// <param name="Problems">What could not be done (for example the model could not be inspected).</param>
/// <param name="Cut">Set when the model was cut: on the way in at the head of a known detector, later where the user chose.</param>
/// <param name="Graph">The graph analysis made with the check (ONNX), for the screens that show it.</param>
public sealed record ModelImportResult(PresetGuess Guess, string? Companion, IReadOnlyList<string> Problems, ModelCutReport? Cut = null,
    ModelGraphReport? Graph = null);

/// <summary>What a long import is doing right now, and the output of the tools it runs. Both are called on a background thread.</summary>
public sealed record ImportProgress(Action<string>? Stage = null, Action<ToolEvent>? ToolOutput = null);

/// <summary>
/// Step 1 "모델": copies the user's file into the project under an ASCII name, inspects it, and — check first
/// (design §5.7) — asks the converter which layers the NPU cannot run. For ONNX the answer is placed on the graph of
/// the model: what is stuck behind those layers, where the model can be cut. A model that ends in the head of a known
/// detector (an exported YOLOv8, an SSD with its box maths attached) is cut there right away; any other cut is the
/// user's choice on the graph (<see cref="CutAsync"/>). The original file stays in the project so the cut can change.
/// </summary>
public sealed class ModelImporter(ProjectStore store, EngineSession? engine)
{
    public static readonly IReadOnlyList<string> ModelExtensions = [".onnx", ".tflite", ".cfg", ".enlight"];

    /// <summary>Files that belong to a model and survive when the model is brought in again from the project's own copy.</summary>
    private static readonly string[] CompanionExtensions = [".weights", ".anchor", ".bin"];

    private static readonly JsonSerializerOptions GraphJson = new() { WriteIndented = false };

    /// <summary>
    /// The most converter runs one check makes: the model, then the part the NPU would get after each operator type the
    /// converter's reader stopped at (yolo26n takes three: it stops at ReduceMax, then at MatMul, then the part reads).
    /// </summary>
    private const int MaxCheckRounds = 6;

    /// <summary>The folder inside <c>out\check</c> where the part the NPU would get is cut out to be checked again.</summary>
    private const string PartDir = "part";

    public static string? FormatOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".onnx" => "onnx",
        ".tflite" => "tflite",
        ".cfg" => "darknet",
        ".enlight" => "enlight",
        _ => null,
    };

    public async Task<ModelImportResult> ImportAsync(ProjectFile project, string sourcePath, CancellationToken ct = default, ImportProgress? progress = null)
    {
        var format = FormatOf(sourcePath) ?? throw new NotSupportedException("지원하지 않는 모델 형식이에요. .onnx, .tflite, .cfg, .enlight 파일을 골라 주세요.");
        var folders = store.FoldersOf(project);
        var problems = new List<string>();

        // a new model replaces the old one (the source may be the copy inside the project when a model is brought in again)
        var fullSource = Path.GetFullPath(sourcePath);
        // brought in again from the copy inside the project: where the user's own file is does not change
        var fromProject = string.Equals(Path.GetDirectoryName(fullSource), Path.GetFullPath(folders.ModelInputDir), StringComparison.OrdinalIgnoreCase);
        var origin = fromProject && project.Model?.Source is { Length: > 0 } known ? known : fullSource;
        foreach (var old in Directory.EnumerateFiles(folders.ModelInputDir))
        {
            if (string.Equals(Path.GetFullPath(old), fullSource, StringComparison.OrdinalIgnoreCase))
                continue;
            if (fromProject && CompanionExtensions.Contains(Path.GetExtension(old), StringComparer.OrdinalIgnoreCase))
                continue; // its companion file is here too and nowhere else
            File.Delete(old);
        }
        var staged = FileStager.StageFile(sourcePath, folders.ModelInputDir);

        project.Model = new ProjectModel
        {
            Source = origin,
            Staged = store.ToRelative(project, staged.Staged),
            Sha256 = staged.Sha256,
            SizeBytes = staged.Size,
            Format = format,
        };

        // model facts (ONNX only for now; runs in its own process because onnx and the SDK cannot share one)
        if (format == "onnx" && engine is not null)
        {
            progress?.Stage?.Invoke("모델 구조를 읽는 중");
            project.Model.Facts = await InspectAsync(folders, staged.Staged, problems, ct).ConfigureAwait(false);
        }

        // check first: which layers can the NPU not run, and (ONNX) where are they on the graph
        ModelGraphReport? graph = null;
        if (format == "onnx" && engine is not null)
            graph = await CheckAsync(project, folders, staged.Staged, null, problems, progress, ct).ConfigureAwait(false);

        // the head of a known detector: cut there right away and let the toolkit's box maths take over
        ModelCutReport? cut = null;
        if (engine is not null && graph?.Proposal is { Decoder: not null, Nodes.Count: > 0 } proposal)
            cut = await CutStagedAsync(project, folders, staged.Staged, proposal.Nodes, "app", proposal.Decoder, problems, progress, ct).ConfigureAwait(false);
        // what cannot run sits in the middle: the build compiles the part in front of it, and the rest of the model runs
        // with ONNX Runtime on the board's CPU once the user says yes to that (design §11, 2026-12-08)
        else if (engine is not null && project.Model.Check is { Outcome: "split", Proposal: { Kind: "split", Nodes.Count: > 0 } split })
            cut = await CutStagedAsync(project, folders, staged.Staged, split.Nodes, "app", null, problems, progress, ct, split: true).ConfigureAwait(false);

        var (guess, companion) = ApplySettings(project, folders, cut, Path.GetDirectoryName(fullSource)!, Path.GetFileNameWithoutExtension(sourcePath), problems);

        // a format without a graph is checked once its companion file is in place (Darknet needs its weights)
        if (format != "onnx" && engine is not null)
        {
            var weights = project.Model.Weights is { } w ? store.ToAbsolute(project, w) : null;
            await CheckAsync(project, folders, staged.Staged, weights, problems, progress, ct).ConfigureAwait(false);
        }

        if (project.Name is "새 프로젝트" or "")
            project.Name = Path.GetFileNameWithoutExtension(origin);
        project.Headline = new ProjectHeadline(); // a new model invalidates every earlier result
        project.Steps.Clear();
        store.Save(project);
        return new ModelImportResult(guess, companion, problems, cut, graph);
    }

    /// <summary>
    /// Cuts the project's model at the operators chosen on the graph: the model as it was brought in is cut again from
    /// scratch, the settings follow what the new outputs look like, and earlier build results no longer count.
    /// With no operators the project goes back to the model as it was brought in.
    /// </summary>
    public async Task<ModelImportResult> CutAsync(ProjectFile project, IReadOnlyList<string> nodes, CancellationToken ct = default, ImportProgress? progress = null)
    {
        var model = project.Model ?? throw new InvalidOperationException("프로젝트에 모델이 없어요.");
        if (engine is null)
            throw new InvalidOperationException("엔진이 아직 설치되지 않아 모델을 자를 수 없어요. 홈에서 설치할 수 있어요.");
        if (model.Format != "onnx")
            throw new NotSupportedException("그래프에서 자르는 것은 ONNX 모델에서만 됩니다.");
        var folders = store.FoldersOf(project);
        var problems = new List<string>();
        var original = store.ToAbsolute(project, model.Original ?? model.Staged);
        if (!File.Exists(original))
            throw new FileNotFoundException("프로젝트 안의 원본 모델을 찾지 못했어요. 모델을 다시 가져와 주세요.", original);

        ModelCutReport? cut = null;
        if (nodes.Count > 0)
        {
            var decoder = model.Check?.Proposal is { Decoder: not null } p && p.Nodes.ToHashSet().SetEquals(nodes) ? p.Decoder : null;
            cut = await CutStagedAsync(project, folders, original, nodes, "user", decoder, problems, progress, ct).ConfigureAwait(false);
            if (cut is null)
                return new ModelImportResult(PresetGuesser.Guess(model.Format, model.Facts), null, problems);
        }
        else if (model.Original is not null)
        {
            // back to the model as it came in
            var extracted = store.ToAbsolute(project, model.Staged);
            if (File.Exists(extracted) && !PathsEqual(extracted, original))
                File.Delete(extracted);
            model.Staged = model.Original;
            model.Original = null;
            model.Prepared = null;
            model.Cut = null;
            model.Sha256 = FileStager.Sha256Of(original);
            model.SizeBytes = new FileInfo(original).Length;
            model.Facts = await InspectAsync(folders, original, problems, ct).ConfigureAwait(false) ?? model.Facts;
        }

        var sourceDir = Path.GetDirectoryName(model.Source) is { Length: > 0 } dir && Directory.Exists(dir) ? dir : folders.ModelInputDir;
        var (guess, companion) = ApplySettings(project, folders, cut, sourceDir, Path.GetFileNameWithoutExtension(original), problems);
        project.Headline = new ProjectHeadline();
        project.Steps.Clear();
        store.Save(project);
        return new ModelImportResult(guess, companion, problems, cut);
    }

    /// <summary>
    /// Runs the check again for the model the project already holds (a project from before the check existed, or after
    /// an engine update). The staged model and the settings are left as they are, but for one case: a check that finds the
    /// model split cuts its NPU part right away, as when the model comes in (<see cref="RunWays.NeedsSplitCut"/>; the
    /// build of such a project otherwise handed the toolkit the whole model, design §11, 2026-12-08).
    /// </summary>
    public async Task<ModelImportResult> CheckAgainAsync(ProjectFile project, CancellationToken ct = default, ImportProgress? progress = null)
    {
        var model = project.Model ?? throw new InvalidOperationException("프로젝트에 모델이 없어요.");
        if (engine is null)
            throw new InvalidOperationException("엔진이 아직 설치되지 않아 점검할 수 없어요. 홈에서 설치할 수 있어요.");
        var folders = store.FoldersOf(project);
        var problems = new List<string>();
        var path = store.ToAbsolute(project, model.Original ?? model.Staged);
        var weights = model.Weights is { } w ? store.ToAbsolute(project, w) : null;
        var graph = await CheckAsync(project, folders, path, weights, problems, progress, ct).ConfigureAwait(false);
        if (RunWays.NeedsSplitCut(model))
        {
            var built = project.Headline.IsBuilt;
            var (cut, guess, companion) = await CutSplitCoreAsync(project, folders, problems, progress, ct).ConfigureAwait(false);
            if (cut is not null)
            {
                if (built)
                    problems.Add("점검 결과에 맞게 NPU가 맡을 앞부분을 떼어 냈어요. 전의 빌드 결과는 쓰지 않으니 다시 빌드해 주세요.");
                store.Save(project);
                return new ModelImportResult(guess, companion, problems, cut, graph);
            }
        }
        store.Save(project);
        return new ModelImportResult(PresetGuesser.Guess(model.Format, model.Facts), null, problems, null, graph);
    }

    /// <summary>
    /// Cuts the NPU part of a model the check found split, as <see cref="ImportAsync"/> does when it finds the split on the
    /// way in: from the model as it came in, at the operators of the check (<see cref="RunWays.NeedsSplitCut"/>; the model
    /// step does it on [ONNX Runtime으로 진행]). The settings become those of a split model ("기타") and earlier build
    /// results no longer count. Throws when the part cannot be cut; nothing changes then.
    /// </summary>
    public async Task<ModelImportResult> CutSplitAsync(ProjectFile project, CancellationToken ct = default, ImportProgress? progress = null)
    {
        var model = project.Model ?? throw new InvalidOperationException("프로젝트에 모델이 없어요.");
        if (engine is null)
            throw new InvalidOperationException("엔진이 아직 설치되지 않아 모델을 자를 수 없어요. 홈에서 설치할 수 있어요.");
        if (model.Check is not { Outcome: "split", Proposal: { Kind: "split", Nodes.Count: > 0 } })
            throw new InvalidOperationException("점검 결과에 나뉘는 곳이 없어요. [다시 점검]을 눌러 주세요.");
        var problems = new List<string>();
        var (cut, guess, companion) = await CutSplitCoreAsync(project, store.FoldersOf(project), problems, progress, ct).ConfigureAwait(false);
        if (cut is null)
            throw new InvalidOperationException(problems.FirstOrDefault() ?? "NPU가 맡을 부분을 떼어 내지 못했어요.");
        store.Save(project);
        return new ModelImportResult(guess, companion, problems, cut);
    }

    /// <summary>The cut of <see cref="CutSplitAsync"/> without the questions and without saving; a null cut leaves the project as it was.</summary>
    private async Task<(ModelCutReport? Cut, PresetGuess Guess, string? Companion)> CutSplitCoreAsync(ProjectFile project, ProjectWorkspace folders,
        List<string> problems, ImportProgress? progress, CancellationToken ct)
    {
        var model = project.Model!;
        var original = store.ToAbsolute(project, model.Original ?? model.Staged);
        if (!File.Exists(original))
            throw new FileNotFoundException("프로젝트 안의 원본 모델을 찾지 못했어요. 모델을 다시 가져와 주세요.", original);
        var cut = await CutStagedAsync(project, folders, original, model.Check!.Proposal!.Nodes, "app", null, problems, progress, ct, split: true).ConfigureAwait(false);
        if (cut is null)
            return (null, PresetGuesser.Guess(model.Format, model.Facts), null);
        var sourceDir = Path.GetDirectoryName(model.Source) is { Length: > 0 } dir && Directory.Exists(dir) ? dir : folders.ModelInputDir;
        var (guess, companion) = ApplySettings(project, folders, cut, sourceDir, Path.GetFileNameWithoutExtension(original), problems);
        project.Headline = new ProjectHeadline(); // the earlier build compiled another model
        project.Steps.Clear();
        return (cut, guess, companion);
    }

    /// <summary>The graph analysis of the project's model: the file made with the check, or made again when it is gone. ONNX only.</summary>
    public async Task<ModelGraphReport?> LoadGraphAsync(ProjectFile project, CancellationToken ct = default)
    {
        if (project.Model is not { Format: "onnx" } model)
            return null;
        var folders = store.FoldersOf(project);
        if (model.Check?.Graph is { } relative && store.ToAbsolute(project, relative) is var file && File.Exists(file))
        {
            try
            {
                await using var stream = File.OpenRead(file);
                if (await JsonSerializer.DeserializeAsync<ModelGraphReport>(stream, cancellationToken: ct).ConfigureAwait(false) is { Ok: true } saved)
                    return saved;
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                // made again below
            }
        }
        if (engine is null)
            return null;
        var path = store.ToAbsolute(project, model.Original ?? model.Staged);
        var layers = model.Check?.Layers ?? [];
        var graph = await AnalyzeAsync(folders, path, layers, model.Check?.BadTypes ?? [], [], ct).ConfigureAwait(false);
        if (graph is not null && model.Check is { } record)
        {
            record.Graph = store.ToRelative(project, Path.Combine(folders.CheckDir, "graph.json"));
            store.Save(project);
        }
        return graph;
    }

    /// <summary>The graph analysis saved with the check, read from disk only (no tool is started). Null when there is none.</summary>
    public ModelGraphReport? ReadSavedGraph(ProjectFile project)
    {
        if (project.Model?.Check?.Graph is not { } relative || ProjectStore.IsDraft(project))
            return null;
        try
        {
            var file = store.ToAbsolute(project, relative);
            return File.Exists(file) && JsonSerializer.Deserialize<ModelGraphReport>(File.ReadAllText(file)) is { Ok: true } saved ? saved : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- the pieces

    private async Task<ModelFacts?> InspectAsync(ProjectWorkspace folders, string onnxPath, List<string> problems, CancellationToken ct)
    {
        try
        {
            var inspection = await engine!.For(folders).InspectModelAsync(onnxPath, ct).ConfigureAwait(false);
            if (inspection.Value is { Ok: true } m)
                return ToFacts(m);
            problems.Add("모델 구조를 읽지 못했어요: " + (inspection.Value?.Problems.FirstOrDefault() ?? $"종료 코드 {inspection.Run.ExitCode}"));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException)
        {
            problems.Add("모델 구조를 읽지 못했어요: " + ex.Message);
        }
        return null;
    }

    /// <summary>The check of design §5.7, recorded in <c>project.Model.Check</c>. Returns the graph analysis (ONNX).</summary>
    private async Task<ModelGraphReport?> CheckAsync(ProjectFile project, ProjectWorkspace folders, string modelPath, string? weights,
        List<string> problems, ImportProgress? progress, CancellationToken ct)
    {
        var model = project.Model!;
        var record = new ModelCheckRecord { CheckedAt = DateTimeOffset.Now };
        model.Check = record;
        var checker = new ModelChecker(engine!);

        progress?.Stage?.Invoke("NPU에서 실행되는지 점검하는 중");
        try
        {
            var check = await checker.CheckStagedAsync(folders, modelPath, weights, progress?.ToolOutput, ct).ConfigureAwait(false);
            record.ElapsedSec = Math.Round(check.Elapsed.TotalSeconds, 1);
            if (model.Format == "onnx" && check.Error is { Code: ToolErrorCode.UnsupportedByNpu, Operator: { } stoppedAt })
            {
                // the converter's reader stopped at an operator type it does not know: the graph says where those
                // operators are, and checking the part in front of them again finds whatever else stops it
                record.BadTypes.Add(stoppedAt);
                record.Outcome = "listed";
            }
            else if (check.Error is { } error)
            {
                (record.Outcome, record.ErrorTitle, record.ErrorDetail) = ("failed", error.Title, error.Detail);
            }
            else if (check.Compatibility is not { } report)
            {
                (record.Outcome, record.ErrorTitle, record.ErrorDetail) = ("failed", "호환성 표를 읽지 못했어요", "로그를 열어 내용을 확인해 주세요.");
            }
            else
            {
                record.TotalLayers = report.Total;
                record.Layers = report.Layers.Select(l => new CheckedLayer { Index = l.Index, Name = l.Name, Type = l.Type, Description = l.Description }).ToList();
                record.Outcome = report.IsFullyCompatible ? "clean" : "listed";
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
        {
            (record.Outcome, record.ErrorTitle, record.ErrorDetail) = ("failed", "점검하지 못했어요", ex.Message);
        }

        if (model.Format != "onnx")
            return null;

        // where those layers are on the graph, what is stuck behind them, where the model can be cut
        progress?.Stage?.Invoke("모델 그래프를 살펴보는 중");
        var graph = await AnalyzeAsync(folders, modelPath, record.Layers, record.BadTypes, problems, ct).ConfigureAwait(false);

        // the reader stops at the first operator type it does not know, so more may wait behind it: the part the answer
        // leaves to the NPU is checked again until it reads and runs, or nothing new turns up
        if (record.BadTypes.Count > 0 && graph is not null)
        {
            string? unsettled = "NPU가 맡을 부분을 끝까지 점검하지 못했어요.";
            while (graph is { Verdict: "tail" or "split", Proposal: { Nodes.Count: > 0 } part } && record.Rounds < MaxCheckRounds)
            {
                record.Rounds++;
                progress?.Stage?.Invoke("NPU가 맡을 부분을 다시 점검하는 중");
                var (again, problem) = await CheckPartAsync(checker, folders, modelPath, part.Nodes, graph.Verdict == "split", progress, ct).ConfigureAwait(false);
                if (again is not null)
                    record.ElapsedSec = Math.Round(record.ElapsedSec + again.Elapsed.TotalSeconds, 1);
                if (again is null)
                {
                    unsettled = problem;
                    break;
                }
                if (again.Error is { Code: ToolErrorCode.UnsupportedByNpu, Operator: { } next } && !record.BadTypes.Contains(next))
                {
                    record.BadTypes.Add(next);
                }
                else if (again.Error is { } error)
                {
                    unsettled = error.Title;
                    break;
                }
                else if (again.Compatibility is { IsFullyCompatible: true })
                {
                    unsettled = null; // the part the answer gives the NPU runs: the answer stands
                    break;
                }
                else if (again.Compatibility is { } report)
                {
                    var added = 0;
                    foreach (var l in report.Layers.Where(l => record.Layers.All(known => known.Name != l.Name)))
                    {
                        record.Layers.Add(new CheckedLayer { Index = l.Index, Name = l.Name, Type = l.Type, Description = l.Description });
                        added++;
                    }
                    if (added == 0)
                    {
                        unsettled = "NPU가 맡을 부분에서 실행하지 못하는 레이어의 위치를 찾지 못했어요.";
                        break;
                    }
                }
                else
                {
                    unsettled = "호환성 표를 읽지 못했어요.";
                    break;
                }
                graph = await AnalyzeAsync(folders, modelPath, record.Layers, record.BadTypes, problems, ct).ConfigureAwait(false);
            }
            if (graph is { Verdict: "blocked" })
                unsettled = null; // no part to check: that is the answer
            if (unsettled is not null && record.Outcome != "failed")
                (record.Outcome, record.ErrorTitle, record.ErrorDetail) = ("failed", "점검을 끝내지 못했어요",
                    unsettled + " 실행하지 못하는 연산: " + string.Join(", ", record.BadTypes) + ".");
            TryDelete(Path.Combine(folders.CheckDir, PartDir));
            // checking a part clears out\check: the answer that stands is written again
            if (graph is not null)
                await SaveGraphAsync(folders, graph, ct).ConfigureAwait(false);
        }
        if (graph is null)
            return null;
        record.Graph = store.ToRelative(project, Path.Combine(folders.CheckDir, "graph.json"));
        record.Ops = graph.Ops;
        record.BlockedOps = graph.BlockedOps;
        foreach (var bad in graph.Bad)
            if (record.Layers.FirstOrDefault(l => l.Name == bad.Layer) is { } layer)
                layer.Node = bad.Node;
        if (record.Outcome != "failed")
        {
            // a layer that could not be placed on the graph leaves the answer a list
            record.Outcome = graph.Unmapped.Count > 0 ? "listed" : graph.Verdict;
            record.BlockedReason = graph.Reason;
        }
        if (graph.Proposal is { } proposal)
            record.Proposal = new ProposedCut
            {
                Kind = proposal.Kind, Decoder = proposal.Decoder, Nodes = [.. proposal.Nodes],
                KeptOps = proposal.Kept, AwayOps = proposal.Away?.Ops ?? 0, CpuMs = proposal.CpuMs,
            };
        if (record.Outcome == "split" && graph.Split is { } split)
            record.Split = new SplitFacts
            {
                NpuOps = split.NpuOps, CpuOps = split.CpuOps, Handovers = split.Tensors.Count, NpuShare = split.NpuShare, CpuMs = split.CpuMs,
                CpuHasLearned = (graph.Proposal?.Away?.WeightLayers ?? 0) > 0, Ticks = [.. split.Ticks],
                Blocking = split.Blocking.Select(b => new BlockingGroup { Op = b.Op, Count = b.Count, Middle = b.Middle }).ToList(),
            };
        record.AllCpuMs = graph.AllCpuMs;
        return graph;
    }

    /// <summary>
    /// Cuts out the part a verdict leaves to the NPU (<c>out\check\part</c>) and checks it with the converter. Returns the
    /// check, or why there is none.
    /// </summary>
    private async Task<(ModelCheckResult? Check, string? Problem)> CheckPartAsync(ModelChecker checker, ProjectWorkspace folders, string modelPath,
        IReadOnlyList<string> nodes, bool split, ImportProgress? progress, CancellationToken ct)
    {
        var dir = Path.Combine(folders.CheckDir, PartDir);
        try
        {
            TryDelete(dir);
            var cut = await engine!.For(folders).CutModelAsync(modelPath, nodes, dir, "part", ct, split).ConfigureAwait(false);
            if (cut.Value is not { Ok: true, Extracted: { } extracted } || !File.Exists(extracted))
                return (null, "NPU가 맡을 부분을 떼어 내지 못했어요: " + (cut.Value?.Problems.FirstOrDefault() ?? $"종료 코드 {cut.Run.ExitCode}"));
            return (await checker.CheckStagedAsync(folders, extracted, null, progress?.ToolOutput, ct).ConfigureAwait(false), null);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException or UnauthorizedAccessException or NotSupportedException)
        {
            return (null, ex.Message);
        }
    }

    private static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // a scratch folder of the check; the next check clears it again
        }
    }

    private static async Task SaveGraphAsync(ProjectWorkspace folders, ModelGraphReport graph, CancellationToken ct)
    {
        Directory.CreateDirectory(folders.CheckDir);
        await File.WriteAllTextAsync(Path.Combine(folders.CheckDir, "graph.json"), JsonSerializer.Serialize(graph, GraphJson), ct).ConfigureAwait(false);
    }

    /// <summary>Runs <c>graph_model.py</c> and keeps its answer as <c>out\check\graph.json</c>.</summary>
    private async Task<ModelGraphReport?> AnalyzeAsync(ProjectWorkspace folders, string modelPath, IReadOnlyList<CheckedLayer> layers,
        IReadOnlyList<string> badTypes, List<string> problems, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(folders.CheckDir);
            string? layersJson = null;
            if (layers.Count > 0)
            {
                layersJson = Path.Combine(folders.CheckDir, "layers.json");
                await File.WriteAllTextAsync(layersJson,
                    JsonSerializer.Serialize(layers.Select(l => new { name = l.Name, type = l.Type, description = l.Description })), ct).ConfigureAwait(false);
            }
            var analysis = await engine!.For(folders).AnalyzeGraphAsync(modelPath, layersJson, 2, ct, badTypes).ConfigureAwait(false);
            if (analysis.Value is { Ok: true } graph)
            {
                await SaveGraphAsync(folders, graph, ct).ConfigureAwait(false);
                return graph;
            }
            problems.Add("모델 그래프를 읽지 못했어요: " + (analysis.Value?.Problems.FirstOrDefault() ?? $"종료 코드 {analysis.Run.ExitCode}"));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException or UnauthorizedAccessException)
        {
            problems.Add("모델 그래프를 읽지 못했어요: " + ex.Message);
        }
        return null;
    }

    /// <summary>
    /// Cuts <paramref name="originalPath"/> (inside the project) at the named operators and makes the result the staged
    /// model. Returns null, with the reason in <paramref name="problems"/>, when the cut could not be made.
    /// </summary>
    private async Task<ModelCutReport?> CutStagedAsync(ProjectFile project, ProjectWorkspace folders, string originalPath, IReadOnlyList<string> nodes,
        string by, string? decoder, List<string> problems, ImportProgress? progress, CancellationToken ct, bool split = false)
    {
        var model = project.Model!;
        progress?.Stage?.Invoke(split ? "NPU가 맡을 부분을 떼어 내는 중" : "모델을 자르는 중");
        try
        {
            var steps = engine!.For(folders);
            var stem = Path.GetFileNameWithoutExtension(originalPath);
            var result = await steps.CutModelAsync(originalPath, nodes, folders.ModelInputDir, stem, ct, split).ConfigureAwait(false);
            if (result.Value is not { Ok: true, Extracted: { } extracted } done || !File.Exists(extracted))
            {
                problems.Add("모델을 자르지 못했어요: " + (result.Value?.Problems.FirstOrDefault() ?? $"종료 코드 {result.Run.ExitCode}"));
                return null;
            }

            // a grid file of an earlier cut does not belong to this one
            var grid = Path.Combine(folders.ModelInputDir, stem + ".bin");
            if (done.Grid is null && model.Prepared == "yolo-v8" && File.Exists(grid))
                File.Delete(grid);

            model.Original = store.ToRelative(project, originalPath);
            model.Staged = store.ToRelative(project, extracted);
            model.Sha256 = FileStager.Sha256Of(extracted);
            model.SizeBytes = new FileInfo(extracted).Length;
            model.Prepared = done.Family == "v8" ? "yolo-v8" : done.Split ? "split" : "cut";
            model.Cut = new ModelCut
            {
                Nodes = [.. done.Nodes], By = by, Decoder = done.Family == "v8" ? "yolo-v8" : decoder,
                KeptOps = done.KeptNodes, AwayOps = done.RemovedNodes,
                Split = done.Split, CpuOps = done.CpuOps, CpuMs = done.CpuMs, BoardCodeGaps = [.. done.BoardCodeGaps],
            };
            if (await InspectAsync(folders, extracted, problems, ct).ConfigureAwait(false) is { } facts)
                model.Facts = facts;
            else if (model.Facts is { } old)
                old.Outputs = done.Outputs.Select(ToFact).ToList();
            return done;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException or UnauthorizedAccessException)
        {
            problems.Add("모델을 자르지 못했어요: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// The settings of a model that runs only with ONNX Runtime (design §11): the outputs of its NPU part are tensors in
    /// the middle of the model, and its own outputs come from ONNX Runtime, so there are no box maths to set.
    /// </summary>
    private static readonly PresetGuess SplitGuess = new("generic-unknown", "NPU가 앞부분만 실행하는 모델이라 출력값을 그대로 둡니다.", []);

    /// <summary>
    /// Fills the settings from what the staged model looks like and puts the companion file the family needs in place:
    /// the grid file made with a YOLOv8 cut, or the file next to the user's model (already in the project when the
    /// model is cut again later).
    /// </summary>
    private (PresetGuess Guess, string? Companion) ApplySettings(ProjectFile project, ProjectWorkspace folders, ModelCutReport? cut,
        string sourceDir, string stem, List<string> problems)
    {
        var model = project.Model!;
        var guess = cut is { Split: true } ? SplitGuess : PresetGuesser.Guess(model.Format, model.Facts);
        var preset = PresetCatalog.Find(guess.PresetId)!;
        preset.ApplyTo(project);
        if (cut?.RegMax is { } regMax)
            project.Options.Convert.DflRegMax = regMax;
        if (guess.NumClass is { } classes && classes != preset.NumClass)
        {
            project.Options.Convert.NumClass = classes;
            project.Options.Labels.Set = "custom"; // the preset's label list has a different length
        }
        if (guess.OutputOrder is not null)
            project.Options.Convert.OutputOrder = guess.OutputOrder;
        project.Options.Convert.ForceOutput = []; // layer names of an earlier model mean nothing for this one

        // the companion file sits next to the model in the toolkit's examples: yolov5m_extracted.onnx + yolov5m.bin
        string? companion = null;
        var baseStem = stem.EndsWith("_extracted", StringComparison.OrdinalIgnoreCase) ? stem[..^"_extracted".Length] : stem;
        string[] wanted = preset.Companion switch
        {
            "grid" => [baseStem + ".bin", stem + ".bin"],
            "anchor" => [baseStem + ".anchor", stem + ".anchor"],
            "weights" => [stem + ".weights"],
            _ => [],
        };
        var found = wanted.Select(n => Path.Combine(sourceDir, n)).FirstOrDefault(File.Exists);
        if (found is null && preset.Companion is { } kind)
        {
            // brought in earlier and still in the project (the model is being cut again, or came from the project's own copy)
            var extension = kind switch { "grid" => ".bin", "anchor" => ".anchor", _ => ".weights" };
            found = Directory.EnumerateFiles(folders.ModelInputDir, "*" + extension).FirstOrDefault();
        }
        project.Options.Convert.PostProcess = null;
        model.Weights = null;
        // only when the settings use it: a head cut like YOLOv8's whose outputs the guess does not take for YOLOv8
        // (YOLO26: 4 box channels) is built as kind "unknown", where a grid file without a class count stops the
        // converter's command line ("--add-detection-post-process needs --num-class")
        if (cut?.Grid is { } generatedGrid && preset.Companion == "grid")
        {
            // made a moment ago, already inside the project
            companion = generatedGrid;
            project.Options.Convert.PostProcess = store.ToRelative(project, generatedGrid);
        }
        else if (found is not null)
        {
            var copy = FileStager.StageFile(found, folders.ModelInputDir);
            companion = copy.Staged;
            if (preset.Companion == "weights")
                model.Weights = store.ToRelative(project, copy.Staged);
            else
                project.Options.Convert.PostProcess = store.ToRelative(project, copy.Staged);
        }
        else if (preset.Companion is not null)
        {
            problems.Add(preset.Companion switch
            {
                "grid" => $"박스 계산 파일({baseStem}.bin)을 모델 옆에서 찾지 못했어요. 설정에서 넣어 주세요.",
                "anchor" => $"anchor 파일({baseStem}.anchor)을 모델 옆에서 찾지 못했어요. 설정에서 넣어 주세요.",
                _ => $"가중치 파일({stem}.weights)을 모델 옆에서 찾지 못했어요. 같은 폴더에 두고 다시 가져와 주세요.",
            });
        }
        return (guess, companion);
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private static ModelFacts ToFacts(ModelInspection m) => new()
    {
        Inputs = m.Inputs.Select(ToFact).ToList(),
        Outputs = m.Outputs.Select(ToFact).ToList(),
        NodeCount = m.NodeCount,
        ParameterCount = m.ParameterCount,
        Opset = m.Opsets.FirstOrDefault(o => o.Domain is "ai.onnx" or "")?.Version,
        Operators = new Dictionary<string, int>(m.Operators),
    };

    private static TensorFact ToFact(OnnxTensor t) => new()
    {
        Name = t.Name,
        Shape = t.Shape.Select(d => d.ValueKind switch
        {
            JsonValueKind.Number => d.GetRawText(),
            JsonValueKind.String => d.GetString() ?? "?",
            _ => "?",
        }).ToList(),
    };
}
