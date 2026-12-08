using System.Globalization;
using System.Text.Json.Serialization;

namespace TopstToolkit.Core.Board;

/// <summary>
/// The ONNX Runtime form of a model on the board (<c>&lt;name&gt;_npu.onnx</c>, next to the three files the runner
/// needs), as the folder's manifest describes it: the file, and what the app's program has to know to turn the model's
/// outputs into boxes or a class for the screen. With it a model runs with ONNX Runtime from any PC.
/// </summary>
public sealed class BoardOrtModel
{
    [JsonPropertyName("file")] public string File { get; init; } = "";
    [JsonPropertyName("sha256")] public string Sha256 { get; init; } = "";
    [JsonPropertyName("bytes")] public long Bytes { get; init; }
    /// <summary>"class", "obj" or "unknown": the project's kind.</summary>
    [JsonPropertyName("task")] public string Task { get; init; } = "unknown";
    /// <summary>The number of classes; 0 when the project does not say.</summary>
    [JsonPropertyName("classes")] public int Classes { get; init; }
    /// <summary>The thresholds the project was compiled with: the runner's post-processing uses the same.</summary>
    [JsonPropertyName("conf")] public double Conf { get; init; } = 0.5;
    [JsonPropertyName("iou")] public double Iou { get; init; } = 0.5;

    /// <summary>
    /// The picture the form takes, [width, height]: what 보드 › 실행 says ("640×640으로 줄여서 보내요") for a model that
    /// runs only with ONNX Runtime, whose folder has no net.so to read it from. Null in older manifests; it comes with
    /// the file, so <see cref="SameAs"/> does not look at it.
    /// </summary>
    [JsonPropertyName("input")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? Input { get; init; }

    /// <summary>The same file (name and content).</summary>
    public bool SameFileAs(BoardOrtModel? other) =>
        other is not null && File == other.File && string.Equals(Sha256, other.Sha256, StringComparison.OrdinalIgnoreCase);

    /// <summary>The same file, read the same way.</summary>
    public bool SameAs(BoardOrtModel? other) =>
        SameFileAs(other) && Task == other!.Task && Classes == other.Classes && Conf == other.Conf && Iou == other.Iou;
}

/// <summary>
/// One model started with ONNX Runtime on the board (보드 › 실행, 실행 방법 "ONNX Runtime", design §11): the app's
/// Python there runs <c>engine\board\ort\ort_serve.py</c>, which the app writes into <c>/tmp/topst-ort</c> before every
/// run — nothing of it is installed. The program opens the model the way the app tells its users to (ONNX Runtime's own
/// functions and the NPU execution provider) and speaks the runner's protocol, so <see cref="BoardRunSession"/> drives
/// both ways of running.
/// </summary>
/// <param name="Python">The app's Python on the board: <c>/opt/topst-toolkit/python/bin/python3.12</c>.</param>
/// <param name="Packages">Where ONNX Runtime and numpy are: <c>/opt/topst-toolkit/ort</c>.</param>
/// <param name="Library">The NPU execution provider's library in that folder.</param>
/// <param name="ModelPath">The <c>_npu.onnx</c> file on the board.</param>
public sealed record BoardOrtRun(string Python, string Packages, string Library, string ModelPath, BoardOrtModel Model)
{
    /// <summary>The program's folder in the board's /tmp: the program, its home while it runs, the profile of its first runs.</summary>
    public const string WorkFolder = "/tmp/topst-ort";
    public const string ScriptName = "ort_serve.py";
    public const string ScriptPath = WorkFolder + "/" + ScriptName;

    /// <summary>The program that comes with the app, next to the provider package: <c>engine\board\ort\ort_serve.py</c>.</summary>
    public static string ScriptFileIn(string helpersDir) =>
        Path.Combine(Path.GetDirectoryName(BoardOrtPackage.FolderIn(helpersDir))!, ScriptName);

    /// <summary>The run of a model folder on the board, with the paths the catalog gives; null when the catalog has no ONNX Runtime.</summary>
    public static BoardOrtRun? For(BoardUtilityCatalog catalog, string remoteDir, BoardOrtModel model)
    {
        if (catalog.OnnxRuntime is not { } ort || catalog.OrtLibraryPath is not { } library
            || catalog.Utilities.FirstOrDefault(u => u.Id == ort.Python) is not { } python)
            return null;
        return new BoardOrtRun(catalog.FolderOf(python) + "/" + python.Program, catalog.FolderOf(ort), library,
            remoteDir.TrimEnd('/') + "/" + model.File, model);
    }

    /// <summary>
    /// The command that starts the program for one NPU. It runs alone and leaves nothing behind: no core file, its home
    /// in the work folder, ONNX Runtime's telemetry (usage data for Microsoft) off, one thread for numpy, Python without
    /// the user's settings and without writing caches (<c>-I -B</c>).
    /// </summary>
    public string Command(int npu)
    {
        static string N(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);
        const string home = WorkFolder + "/home";
        var task = Model.Task is "class" or "obj" ? Model.Task : "unknown";
        return "ulimit -c 0; " +
               $"export HOME={home} XDG_CACHE_HOME={home}/.cache {BoardOrtInstaller.TelemetrySwitch}=1 OPENBLAS_NUM_THREADS=1 OMP_NUM_THREADS=1; " +
               $"exec {SshClient.Quote(Python)} -I -B {ScriptPath} --model {SshClient.Quote(ModelPath)} --library {SshClient.Quote(Library)} " +
               $"--packages {SshClient.Quote(Packages)} --npu {npu.ToString(CultureInfo.InvariantCulture)} --task {task} " +
               $"--classes {Math.Max(0, Model.Classes).ToString(CultureInfo.InvariantCulture)} --conf {N(Model.Conf)} --iou {N(Model.Iou)} --work {WorkFolder}";
    }

    /// <summary>
    /// The shell script (for <c>sh -s</c>) that writes the program into the work folder: under another name first, so
    /// a program that is running there is never half replaced.
    /// </summary>
    public static string PlaceScript(string program)
    {
        var text = program.ReplaceLineEndings("\n");
        var end = "TOPST_ORT_SERVE_END";
        while (text.Contains(end, StringComparison.Ordinal))
            end += "_";                                          // never a line of the program
        return "set -e\numask 077\n" +
               $"mkdir -p {WorkFolder}/home\n" +
               $"cat > {ScriptPath}.new <<'{end}'\n" + text + (text.EndsWith('\n') ? "" : "\n") + end + "\n" +
               $"mv -f {ScriptPath}.new {ScriptPath}\n";
    }
}
