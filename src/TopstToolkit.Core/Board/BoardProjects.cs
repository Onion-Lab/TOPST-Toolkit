using TopstToolkit.Core.Export;
using TopstToolkit.Core.Pipeline;
using TopstToolkit.Core.Presets;
using TopstToolkit.Core.Projects;
using TopstToolkit.Engine;
using TopstToolkit.Engine.Parsing;

namespace TopstToolkit.Core.Board;

/// <summary>What the board side needs from a project: its files for the board, its letterbox, its class names.</summary>
public static class BoardProjects
{
    /// <summary>
    /// The project's model for the board, or null when it is not built (no compiler output with net.so). Its manifest
    /// carries the class names and the letterbox, so the model runs the same way from any PC.
    /// </summary>
    /// <param name="withOrt">
    /// Also the project's ONNX Runtime form, for a run with ONNX Runtime: the file in <c>out\ort</c> as it is now (the
    /// caller writes it first, <see cref="ProjectBuilder.WriteOrtModelAsync"/>). Null when the project has none.
    /// </param>
    public static BoardDeployment? Deployment(ProjectStore store, ProjectFile project, string title, EngineLayout? layout, bool withOrt = false)
    {
        if (FilesFor(store, project) is not { } files)
            return null;
        var manifest = BoardAgent.ManifestFor(project.Id, project.Name, title, project.Task ?? "", files,
            ClassNames(store, project, layout), project.Options.Convert.Letterbox);
        if (!withOrt)
            return new BoardDeployment(BoardAgent.FolderFor(project.Id), files, manifest);
        if (OrtModelFor(store, project) is not var (file, model))
            return null;
        return new BoardDeployment(BoardAgent.FolderFor(project.Id), files, manifest.With(manifest.Deployed, model), file);
    }

    /// <summary>
    /// The project's ONNX Runtime form as it goes to the board: the file in <c>out\ort</c>, and what the folder's
    /// manifest says of it (the project's kind, its number of classes and the thresholds it was compiled with, so the
    /// boxes of the two ways of running are picked alike). A project of kind "기타" whose model gives boxes by itself
    /// (<see cref="ModelBoxes"/>, an Ultralytics detection model) is read as a detector with the classes of its file.
    /// Null when the file is not there.
    /// </summary>
    public static (string File, BoardOrtModel Model)? OrtModelFor(ProjectStore store, ProjectFile project)
    {
        if (OrtFileOf(store, project) is not { } file)
            return null;
        var boxes = ModelBoxes.Of(store, project);
        return (file, new BoardOrtModel
        {
            File = Path.GetFileName(file), Sha256 = BoardAgent.Sha256Of(file), Bytes = new FileInfo(file).Length,
            Task = project.Task is "class" or "obj" ? project.Task : boxes is not null ? "obj" : "unknown",
            Classes = project.Task == "obj" ? project.Options.Convert.NumClass ?? 0 : boxes?.Names.Count ?? 0,
            Conf = project.Options.Compile.ThConf, Iou = project.Options.Compile.ThIou,
            // the written model's input is uint8 [1, height, width, 3]
            Input = OrtFiles.LoadReport(store.FoldersOf(project).OrtDir)?.Input?.Shape is [_, var h, var w, _] ? [w, h] : null,
        });
    }

    /// <summary>The project's ONNX Runtime form in <c>out\ort</c> (<c>&lt;name&gt;_npu.onnx</c>), or null when it is not written.</summary>
    public static string? OrtFileOf(ProjectStore store, ProjectFile project)
    {
        if (BuildPaths.For(store, project) is not { } paths)
            return null;
        var file = Path.Combine(store.FoldersOf(project).OrtDir, OrtFiles.ModelName(paths.Stem));
        return File.Exists(file) ? file : null;
    }

    /// <summary>
    /// The three files the board needs from the project's build, or null when one is missing. Hashes nothing. A model
    /// that runs only with ONNX Runtime (design §11) has no net.so, and the app's runner cannot run it: its folder gets
    /// the other two, and the model goes as its ONNX Runtime form.
    /// </summary>
    public static IReadOnlyList<string>? FilesFor(ProjectStore store, ProjectFile project)
    {
        if (BuildPaths.For(store, project) is not { } paths)
            return null;
        var split = project.Model is { } model && RunWays.IsSplit(model);
        var files = BoardAgent.ModelFiles.Where(f => !split || f != "net.so").Select(f => Path.Combine(paths.CodeDir, f)).ToList();
        return files.All(File.Exists) ? files : null;
    }

    /// <summary>The network's buffers in the NPU's reserved memory (code, weights, work, input, output), 0 when unknown.</summary>
    public static long NpuBytesNeeded(ProjectStore store, ProjectFile project) =>
        BuildPaths.For(store, project) is { } paths && NetworkBuffers.ParseFile(Path.Combine(paths.CodeDir, "network_buf.txt")) is { } buffers
            ? buffers.Total
            : 0;

    /// <summary>
    /// The names to show for the project's classes (Korean where the app knows the word, as on the 결과 screen):
    /// the user's own names first, then the label file the toolkit gets, then the names in the model file of a model
    /// that gives boxes by itself (<see cref="ModelBoxes"/>). Null when the project has none.
    /// </summary>
    public static IReadOnlyList<string>? ClassNames(ProjectStore store, ProjectFile project, EngineLayout? layout)
    {
        var names = LabelImporter.DisplayNames(store, project)
                    ?? (new BoardPackager(store, layout).LabelsOf(project) is { } file ? LabelImporter.ReadNames(file) : null)
                    ?? ModelBoxes.Of(store, project)?.Names;
        return names?.Select(LabelNames.Display).ToList();
    }

    /// <summary>
    /// The name of a class the board reports. Detection networks count from 1 (the background's place, feature/08 §2),
    /// classification networks from 0, the same numbers the PC simulation gives.
    /// </summary>
    public static string NameOf(IReadOnlyList<string>? names, string type, int number)
    {
        var index = type == "obj" ? number - 1 : number;
        return names is not null && index >= 0 && index < names.Count ? names[index] : $"클래스 {number}";
    }
}
