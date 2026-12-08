using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TopstToolkit.Core.Board;

/// <summary>A model folder on the board, as <c>topst-runner models</c> lists it.</summary>
public sealed class BoardModelInfo
{
    [JsonPropertyName("path")] public string Path { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    /// <summary>"class", "obj", "custom" or "none" (read from its net.so).</summary>
    [JsonPropertyName("type")] public string? Type { get; init; }
    [JsonPropertyName("input")] public int[] Input { get; init; } = [];
    [JsonPropertyName("bytes")] public long Bytes { get; init; }
    [JsonPropertyName("mtime")] public long? ModifiedUnix { get; init; }
    /// <summary>Put there by this app (in <see cref="BoardAgent.ModelRoot"/>); otherwise one of the board's own.</summary>
    [JsonPropertyName("app")] public bool ByApp { get; init; }
    [JsonPropertyName("manifest")] public BoardManifest? Manifest { get; init; }
    [JsonPropertyName("error")] public string? Error { get; init; }

    /// <summary>
    /// The folder has net.so, so the app's runner runs it (실행 방법 "기본"): every folder <c>topst-runner models</c>
    /// lists. False for a model that runs only with ONNX Runtime (design §11), which the runner does not list:
    /// <see cref="BoardAgent.ListModelsAsync"/> finds those itself.
    /// </summary>
    [JsonIgnore] public bool HasBasic { get; init; } = true;

    /// <summary>Its ONNX Runtime form is in the folder (실행 방법 "ONNX Runtime"): the manifest describes it.</summary>
    [JsonIgnore] public bool HasOrt => Manifest?.Ort is { File.Length: > 0 };
}

/// <summary><c>topst.json</c> in a model folder the app put on the board: what it is and the hashes of its files.</summary>
public sealed class BoardManifest
{
    [JsonPropertyName("schema")] public int Schema { get; init; } = 1;
    [JsonPropertyName("project")] public string Project { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("model")] public string Model { get; init; } = "";
    [JsonPropertyName("task")] public string Task { get; init; } = "";
    [JsonPropertyName("files")] public Dictionary<string, string> Files { get; init; } = [];
    [JsonPropertyName("deployed")] public string Deployed { get; init; } = "";

    /// <summary>
    /// The names the screen shows for the classes (the project's own, or its label set in Korean where the app knows the
    /// word), so the model shows names on any PC — also where its project is not in the workspace. Null in older manifests.
    /// </summary>
    [JsonPropertyName("labels")] public List<string>? Labels { get; init; }

    /// <summary>Pictures are padded to a square before the resize (the project's letterbox). Null in older manifests.</summary>
    [JsonPropertyName("letterbox")] public bool? Letterbox { get; init; }

    /// <summary>
    /// The model's ONNX Runtime form in the same folder (보드 › 실행, 실행 방법 "ONNX Runtime"); null when it was never
    /// run that way. It belongs to the three files in <see cref="Files"/>: when they change it goes.
    /// </summary>
    [JsonPropertyName("ort")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BoardOrtModel? Ort { get; init; }

    /// <summary>
    /// The same model, but the names, the letterbox or what is said of its ONNX Runtime form are not what
    /// <paramref name="wanted"/> says: only the manifest goes again.
    /// </summary>
    public static bool DescribesDifferently(BoardManifest there, BoardManifest wanted) =>
        there.Letterbox != wanted.Letterbox || !(there.Labels ?? []).SequenceEqual(wanted.Labels ?? [])
        || !(wanted.Ort is null ? there.Ort is null : wanted.Ort.SameAs(there.Ort));

    /// <summary>This manifest with the time it first went to the board kept.</summary>
    public BoardManifest WithDeployed(string deployed) => With(deployed, Ort);

    /// <summary>This manifest with another time and another ONNX Runtime form.</summary>
    public BoardManifest With(string deployed, BoardOrtModel? ort) => new()
    {
        Schema = Schema, Project = Project, Name = Name, Model = Model, Task = Task, Files = Files, Deployed = deployed,
        Labels = Labels, Letterbox = Letterbox, Ort = ort,
    };
}

/// <summary>
/// What goes to the board for one project: the three files the board needs and the manifest. With
/// <paramref name="OrtFile"/> also the model's ONNX Runtime form, which the manifest's <see cref="BoardManifest.Ort"/> describes.
/// </summary>
public sealed record BoardDeployment(string Folder, IReadOnlyList<string> Files, BoardManifest Manifest, string? OrtFile = null)
{
    public long Bytes => Files.Sum(f => new FileInfo(f).Length) + (OrtFile is null ? 0 : new FileInfo(OrtFile).Length);
}

public sealed record BoardDeployResult(string RemoteDir, bool Skipped, long Bytes);

/// <summary>What a deployment has to do, given the manifest that is on the board (<see cref="BoardAgent.PlanFor"/>).</summary>
/// <param name="SendModel">The three files go.</param>
/// <param name="SendOrt">The model's ONNX Runtime form goes.</param>
/// <param name="Manifest">The manifest to write; null when the board's says everything already.</param>
public sealed record BoardDeployPlan(bool SendModel, bool SendOrt, BoardManifest? Manifest)
{
    /// <summary>No file of the model goes: the board has them.</summary>
    public bool Skipped => !SendModel && !SendOrt;
}

public sealed class BoardBenchResult
{
    [JsonPropertyName("count")] public int Count { get; init; }
    [JsonPropertyName("avg")] public double Average { get; init; }
    [JsonPropertyName("min")] public double Min { get; init; }
    [JsonPropertyName("max")] public double Max { get; init; }
    [JsonPropertyName("median")] public double Median { get; init; }
    [JsonPropertyName("npu")] public int Npu { get; init; }
    [JsonPropertyName("error")] public string? Error { get; init; }
}

/// <summary>A check before a model goes to the board: the line the screen shows, and the numbers behind it.</summary>
public sealed record BoardCheck(string Text, bool Ok, string Detail);

/// <summary>One report of <c>topst-runner soak</c>: how long it ran, how many runs, the average of the last stretch.</summary>
public sealed record BoardSoakPoint(double Seconds, long Runs, double AverageMs, double Temperature);

/// <summary>
/// The app's side of the board (design §5.10): the runner it installs (<c>/usr/bin/topst-runner</c>, skipped when the
/// same version is there), the model folders it puts in <c>/usr/share/topst-toolkit</c> (skipped when the same files are
/// there), and the board's own models. Writes nowhere else on the board, except its working files in <c>/tmp</c>.
/// </summary>
public sealed class BoardAgent
{
    public const string RunnerPath = "/usr/bin/topst-runner";
    public const string ModelRoot = "/usr/share/topst-toolkit";
    public const string ManifestName = "topst.json";
    public static readonly string[] ModelFiles = ["net.so", "npu_cmd.bin", "quantized_network.bin"];

    /// <summary>The runner program that comes with the app, built from <c>topst_runner.c</c> for the release.</summary>
    public const string RunnerFileName = "topst-runner";

    /// <summary>The bytes in the runner program before its version ("3+1a2b3c4d5e6f", ended by a 0 byte).</summary>
    private static readonly byte[] VersionMarker = Encoding.ASCII.GetBytes("TOPST-RUNNER-VERSION=");

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };

    public BoardAgent(SshClient ssh, string runnerFile)
    {
        Ssh = ssh;
        RunnerFile = runnerFile;
        RunnerVersion = ReadRunnerVersion(runnerFile);
    }

    public SshClient Ssh { get; }
    public string RunnerFile { get; }
    public string RunnerVersion { get; }

    /// <summary>
    /// The runner that comes with the app: <c>engine\board\topst-runner</c> next to the helper scripts, an AArch64 Linux
    /// program (C, no Python needed on the board) that the release builds from <c>engine\board\topst_runner.c</c>.
    /// </summary>
    public static string RunnerFileIn(string helpersDir) =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(helpersDir))!, "board", RunnerFileName);

    /// <summary>The version the runner program reports (<c>topst-runner version</c>), read from the file without running it.</summary>
    public static string ReadRunnerVersion(string runnerFile)
    {
        var bytes = File.ReadAllBytes(runnerFile);
        var at = bytes.AsSpan().IndexOf(VersionMarker);
        if (at < 0)
            throw new InvalidDataException("no version in " + runnerFile);
        var rest = bytes.AsSpan(at + VersionMarker.Length);
        var end = rest.IndexOf((byte)0);
        var version = Encoding.ASCII.GetString(end < 0 ? rest : rest[..end]);
        return Regex.IsMatch(version, "^[0-9]+(\\+[0-9a-f]+)?$") ? version : throw new InvalidDataException($"unreadable version '{version}' in {runnerFile}");
    }

    /// <summary>Puts the runner in <c>/usr/bin</c> unless the same version is already there. True when it was installed now.</summary>
    public async Task<bool> EnsureRunnerAsync(CancellationToken ct = default)
    {
        var current = await Ssh.RunAsync($"{RunnerPath} version 2>/dev/null || echo none", ct: ct).ConfigureAwait(false);
        if (current.StdOut.Trim() == RunnerVersion)
            return false;
        // through /tmp, then install: a half-copied runner never sits in /usr/bin
        await Ssh.RunCheckedAsync("mkdir -p /tmp/topst-upload", ct: ct).ConfigureAwait(false);
        await Ssh.UploadAsync([RunnerFile], "/tmp/topst-upload", ct).ConfigureAwait(false);
        await Ssh.RunCheckedAsync($"install -m 0755 /tmp/topst-upload/{RunnerFileName} {RunnerPath} && rm -rf /tmp/topst-upload", ct: ct).ConfigureAwait(false);
        var installed = (await Ssh.RunCheckedAsync($"{RunnerPath} version", ct: ct).ConfigureAwait(false)).Trim();
        if (installed != RunnerVersion)
            throw new BoardException(BoardFailure.Command, "보드에 실행기를 설치하지 못했어요", $"expected {RunnerVersion}, got '{installed}'");
        return true;
    }

    /// <summary>
    /// The models on the board: the folders the runner can run (it lists those with net.so), and the app's folders of a
    /// model that runs only with ONNX Runtime (design §11: no net.so, but the manifest and the ONNX Runtime form), which
    /// the same command looks for after the runner's answer. One connection; it only reads.
    /// </summary>
    public async Task<IReadOnlyList<BoardModelInfo>> ListModelsAsync(CancellationToken ct = default)
    {
        var text = await Ssh.RunCheckedAsync($"{RunnerPath} models --root {ModelRoot} && {{ echo {OrtOnlyMarker}; {OrtOnlyScan}; true; }}", ct: ct)
            .ConfigureAwait(false);
        return ParseModels(text);
    }

    /// <summary>The line between the runner's answer and the folders the scan after it found (<see cref="ListModelsAsync"/>).</summary>
    public const string OrtOnlyMarker = "@@topst-ort-only";

    /// <summary>
    /// Every folder of <see cref="ModelRoot"/> without net.so that has the manifest and an ONNX Runtime form: <c>@@folder</c>
    /// and its path, "size time name" of each of its files, <c>@@manifest</c> and the manifest. POSIX sh and the tools
    /// every board has (ls, stat, cat); it only reads.
    /// </summary>
    private static readonly string OrtOnlyScan =
        "for d in " + ModelRoot + "/*/; do " +
        "[ -e \"${d}net.so\" ] && continue; " +
        "[ -f \"${d}" + ManifestName + "\" ] || continue; " +
        "ls \"${d}\"*" + Pipeline.OrtFiles.ModelSuffix + " >/dev/null 2>&1 || continue; " +
        "echo \"@@folder ${d%/}\"; " +
        "stat -c '%s %Y %n' \"${d}\"* 2>/dev/null; " +
        "echo @@manifest; " +
        "cat \"${d}" + ManifestName + "\" 2>/dev/null; echo; " +
        "done";

    private static readonly Regex FileLine = new(@"^(\d+) (\d+) (.+)$", RegexOptions.Compiled);

    /// <summary>The models in what <see cref="ListModelsAsync"/> prints: the runner's answer, then what the scan after it found.</summary>
    public static List<BoardModelInfo> ParseModels(string text)
    {
        var marker = Regex.Match(text, "^" + Regex.Escape(OrtOnlyMarker) + "\r?$", RegexOptions.Multiline);
        using var doc = JsonDocument.Parse(marker.Success ? text[..marker.Index] : text);
        var models = doc.RootElement.GetProperty("models").Deserialize<List<BoardModelInfo>>(Json) ?? [];
        if (marker.Success)
            models.AddRange(ParseOrtOnly(text[(marker.Index + marker.Length)..]));
        return models;
    }

    /// <summary>
    /// The folders the scan printed (<see cref="OrtOnlyScan"/>): models the app put there that run only with ONNX Runtime.
    /// A folder whose manifest does not read, or does not describe an ONNX Runtime form that is there, is left out.
    /// </summary>
    public static List<BoardModelInfo> ParseOrtOnly(string text)
    {
        var models = new List<BoardModelInfo>();
        string? folder = null;
        var files = new List<(long Bytes, long Time, string Name)>();
        StringBuilder? manifest = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("@@folder ", StringComparison.Ordinal))
            {
                Add();
                folder = line["@@folder ".Length..].Trim();
            }
            else if (folder is null)
                continue;
            else if (manifest is not null)
                manifest.AppendLine(line);
            else if (line == "@@manifest")
                manifest = new StringBuilder();
            else if (FileLine.Match(line) is { Success: true } m && long.TryParse(m.Groups[1].Value, out var bytes) && long.TryParse(m.Groups[2].Value, out var time))
                files.Add((bytes, time, m.Groups[3].Value));
        }
        Add();
        return models;

        void Add()
        {
            if (folder is { Length: > 0 } path && manifest is not null && OrtOnlyModel(path, files, manifest.ToString()) is { } model)
                models.Add(model);
            folder = null;
            files.Clear();
            manifest = null;
        }
    }

    private static BoardModelInfo? OrtOnlyModel(string folder, IReadOnlyList<(long Bytes, long Time, string Name)> files, string manifestText)
    {
        BoardManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<BoardManifest>(manifestText, Json);
        }
        catch (JsonException)
        {
            return null;
        }
        static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];
        if (manifest?.Ort is not { File.Length: > 0 } ort || !files.Any(f => NameOf(f.Name) == ort.File))
            return null;
        return new BoardModelInfo
        {
            Path = folder,
            Name = NameOf(folder),
            Type = ort.Task is "class" or "obj" ? ort.Task : "none",
            Input = ort.Input is [var w, var h] ? [w, h] : [],
            Bytes = files.Where(f => NameOf(f.Name) != ManifestName).Sum(f => f.Bytes),
            ModifiedUnix = files.First(f => NameOf(f.Name) == ort.File).Time,
            ByApp = true,
            Manifest = manifest,
            HasBasic = false,
        };
    }

    /// <summary>The folder name of a project's model on the board: its id, which is ASCII and does not change.</summary>
    public static string FolderFor(string projectId)
    {
        var name = Regex.Replace(projectId, "[^A-Za-z0-9._-]", "-").Trim('-', '.');
        return name.Length == 0 ? throw new ArgumentException("empty project id", nameof(projectId)) : name;
    }

    public static string RemoteDirOf(string folder) => $"{ModelRoot}/{folder}";

    /// <summary>The manifest of a deployment: the hashes decide whether the board already has these files.</summary>
    public static BoardManifest ManifestFor(string projectId, string name, string model, string task, IReadOnlyList<string> files,
        IReadOnlyList<string>? labels = null, bool? letterbox = null) => new()
    {
        Project = projectId, Name = name, Model = model, Task = task,
        Files = files.ToDictionary(f => System.IO.Path.GetFileName(f), Sha256Of),
        Deployed = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture),
        Labels = labels?.ToList(), Letterbox = letterbox,
    };

    public static bool SameFiles(BoardManifest? a, BoardManifest b) =>
        a is not null && a.Files.Count == b.Files.Count && b.Files.All(kv => a.Files.TryGetValue(kv.Key, out var hash) && string.Equals(hash, kv.Value, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// What a deployment has to do when the board's folder has the manifest <paramref name="there"/> (null: none, or
    /// one that does not read). The three files go unless the same ones are there. The model's ONNX Runtime form
    /// (<see cref="BoardDeployment.OrtFile"/>) goes the same way: only when the board does not have that file. A
    /// deployment without one leaves the form that is there alone as long as the three files are the same, and takes
    /// it away with them when they change. The manifest goes whenever a file goes, and alone when only what it says
    /// changed (the names, the letterbox, how the ONNX Runtime form is read); the time of the first deployment stays
    /// as long as the three files do.
    /// </summary>
    public static BoardDeployPlan PlanFor(BoardManifest? there, BoardDeployment deployment)
    {
        var wanted = deployment.Manifest;
        var same = SameFiles(there, wanted);
        var ortThere = same ? there!.Ort : null;                    // the form of other files is of no use
        var wantsOrt = deployment.OrtFile is not null && wanted.Ort is not null;
        var sendOrt = wantsOrt && !wanted.Ort!.SameFileAs(ortThere);
        if (same && !sendOrt)
        {
            var kept = wanted.With(there!.Deployed, wantsOrt ? wanted.Ort : ortThere);
            return new BoardDeployPlan(false, false, BoardManifest.DescribesDifferently(there, kept) ? kept : null);
        }
        return new BoardDeployPlan(!same, wantsOrt, wanted.With(same ? there!.Deployed : wanted.Deployed, wantsOrt ? wanted.Ort : null));
    }

    /// <summary>Copies a project's model to the board, as <see cref="PlanFor"/> says for what is there.</summary>
    public async Task<BoardDeployResult> DeployAsync(BoardDeployment deployment, CancellationToken ct = default)
    {
        var remote = RemoteDirOf(deployment.Folder);
        var existing = await Ssh.RunAsync($"cat {SshClient.Quote(remote + "/" + ManifestName)} 2>/dev/null", ct: ct).ConfigureAwait(false);
        BoardManifest? there = null;
        if (existing.Ok && existing.StdOut.TrimStart().StartsWith('{'))
        {
            try { there = JsonSerializer.Deserialize<BoardManifest>(existing.StdOut, Json); }
            catch (JsonException) { there = null; }
        }
        var plan = PlanFor(there, deployment);
        if (plan.Manifest is null)
            return new BoardDeployResult(remote, true, 0);
        var staging = Path.Combine(Path.GetTempPath(), "topst-board", deployment.Folder);
        Directory.CreateDirectory(staging);
        var manifest = Path.Combine(staging, ManifestName);
        File.WriteAllText(manifest, JsonSerializer.Serialize(plan.Manifest, Json), new UTF8Encoding(false));
        if (plan.Skipped)
        {
            // the same files, but what the manifest says of them is missing or changed
            await Ssh.UploadAsync([manifest], remote, ct).ConfigureAwait(false);
            return new BoardDeployResult(remote, true, 0);
        }

        var files = new List<string>(plan.SendModel ? deployment.Files : []);
        if (plan.SendOrt)
            files.Add(deployment.OrtFile!);
        // The manifest goes last: a folder without it (an interrupted copy) is copied again next time. An ONNX Runtime
        // form that is there belongs to other files or is about to be replaced, so it goes first.
        await Ssh.RunCheckedAsync($"mkdir -p {SshClient.Quote(remote)} && rm -f {SshClient.Quote(remote + "/" + ManifestName)} " +
                                  $"{SshClient.Quote(remote)}/*{Pipeline.OrtFiles.ModelSuffix}", ct: ct).ConfigureAwait(false);
        await Ssh.UploadAsync(files, remote, ct).ConfigureAwait(false);
        await Ssh.UploadAsync([manifest], remote, ct).ConfigureAwait(false);
        return new BoardDeployResult(remote, false, files.Sum(f => new FileInfo(f).Length));
    }

    /// <summary>Deletes a model folder the app put on the board (never one of the board's own).</summary>
    public Task DeleteModelAsync(string folder, CancellationToken ct = default)
    {
        if (folder != FolderFor(folder))
            throw new ArgumentException("not a folder name of the app", nameof(folder));
        return Ssh.RunCheckedAsync($"rm -rf {SshClient.Quote(RemoteDirOf(folder))}", ct: ct);
    }

    /// <summary>
    /// The clocks the board runs its NPU at (debugfs, read only): core, AXI, APB and the NPU's CPU of cluster 0, in MHz —
    /// what the estimate of 6 성능 has to assume (Pipeline.PerfClocks). Null when the board does not say (no debugfs).
    /// </summary>
    public async Task<Pipeline.NpuClocks?> ReadClocksAsync(CancellationToken ct = default)
    {
        string[] names = ["npubus0_core", "npubus0_axi", "npubus_apb", "npubus0_cpu"];
        var result = await Ssh.RunAsync(string.Join(' ', names.Select(n => $"cat /sys/kernel/debug/clk/{n}/clk_rate")) + " 2>/dev/null",
            timeout: TimeSpan.FromSeconds(15), ct: ct).ConfigureAwait(false);
        var hz = result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => long.TryParse(l, out var v) ? v : 0).ToArray();
        return hz.Length == names.Length && hz.All(v => v > 0)
            ? new Pipeline.NpuClocks(hz[0] / 1e6, hz[1] / 1e6, hz[2] / 1e6, hz[3] / 1e6)
            : null;
    }

    /// <summary>Runs the network alone on one NPU <paramref name="count"/> times (no picture): the board's real time.</summary>
    public async Task<BoardBenchResult> BenchAsync(string modelDir, int npu, int count = 100, CancellationToken ct = default)
    {
        var text = await Ssh.RunCheckedAsync($"{RunnerPath} bench --model {SshClient.Quote(modelDir)} --npu {npu} --count {count}",
            TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "{}";
        return JsonSerializer.Deserialize<BoardBenchResult>(line, Json) ?? new BoardBenchResult { Error = "no result" };
    }

    /// <summary>
    /// Runs the network without a pause for <paramref name="duration"/> (the board heats up as it would in use) and
    /// reports every <paramref name="every"/>: runs so far, the average time, the hottest sensor. Stopping ends it on the board too.
    /// </summary>
    public async Task<IReadOnlyList<BoardSoakPoint>> SoakAsync(string modelDir, int npu, TimeSpan duration, TimeSpan every,
        Action<BoardSoakPoint> onPoint, CancellationToken ct = default)
    {
        var seconds = duration.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
        var step = every.TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        using var process = Ssh.Start($"{RunnerPath} soak --model {SshClient.Quote(modelDir)} --npu {npu} --seconds {seconds} --every {step}");
        process.StandardInput.Close();
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var points = new List<BoardSoakPoint>();
        try
        {
            while (await process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (!line.TrimStart().StartsWith('{'))
                    continue;
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.TryGetProperty("error", out var error))
                    throw new BoardException(BoardFailure.Command, "보드에서 모델을 돌리지 못했어요", error.GetString());
                if (root.TryGetProperty("done", out _))
                    break;
                var point = new BoardSoakPoint(root.GetProperty("t").GetDouble(), root.GetProperty("runs").GetInt64(),
                    root.GetProperty("avg").GetDouble(), root.GetProperty("temp").GetDouble());
                points.Add(point);
                onPoint(point);
            }
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        }
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        if (process.ExitCode == 255 && points.Count == 0 && !ct.IsCancellationRequested)
            throw SshClient.Classify(await stderr.ConfigureAwait(false));
        return points;
    }

    /// <summary>Removes the app's working files in /tmp (not the models, not the runner).</summary>
    public Task CleanTempAsync(CancellationToken ct = default) =>
        Ssh.RunCheckedAsync("rm -rf /tmp/topst-runner /tmp/topst-upload " + BoardOrtRun.WorkFolder, ct: ct);

    public Task RebootAsync(CancellationToken ct = default) =>
        Ssh.RunAsync("(sleep 1; reboot) >/dev/null 2>&1 &", ct: ct);

    /// <summary>
    /// Before a model goes to the board: the NPU's reserved memory (the network's buffers, from the compiler's
    /// network_buf.txt), the board's storage and its NPU library.
    /// </summary>
    public static IReadOnlyList<BoardCheck> Checks(BoardStatus status, long npuBytesNeeded, long filesBytes, bool alreadyThere)
    {
        var memoryOk = npuBytesNeeded <= 0 || npuBytesNeeded <= status.NpuMemory.Free;
        var diskOk = alreadyThere || filesBytes <= status.Disk.Free;
        var libraryOk = status.HasNpuLibrary != false;
        var devicesOk = status.NpuDevices.Length == 0 || status.NpuDevices.All(d => d);
        return
        [
            new(memoryOk ? "NPU용 메모리 충분" : "NPU용 메모리 부족", memoryOk,
                npuBytesNeeded > 0 ? $"{Mb(npuBytesNeeded)} 필요 · {Mb(status.NpuMemory.Free)} 남음" : $"{Mb(status.NpuMemory.Free)} 남음"),
            new(diskOk ? "저장 공간 충분" : "저장 공간 부족", diskOk,
                alreadyThere ? "같은 모델이 이미 있어요" : $"{Mb(filesBytes)} 필요 · {Mb(status.Disk.Free)} 남음"),
            new(libraryOk && devicesOk ? "보드 소프트웨어 호환" : !libraryOk ? "NPU 라이브러리가 없어요" : "NPU 장치가 없어요", libraryOk && devicesOk,
                "libtcndnpu.so.1 · /dev/npu0 · /dev/npu1"),
        ];
    }

    /// <summary>
    /// The extra check of a run with ONNX Runtime: the board has it, installed by the app (보드 › 유틸리티) and found by
    /// the app's Python. <paramref name="state"/> is null when the board could not be asked.
    /// </summary>
    public static BoardCheck OrtCheck(BoardOrtState? state) => state is { Usable: true }
        ? new($"ONNX Runtime {state.Version} 있음".Replace("  ", " "), true, state.Numpy is { Length: > 0 } numpy ? $"NumPy {numpy}도 함께 있어요" : "유틸리티 탭에서 설치한 것")
        : new("ONNX Runtime이 없어요", false, "유틸리티 탭에서 먼저 설치해 주세요");

    public static string Mb(long bytes) => bytes >= 1L << 30
        ? (bytes / (double)(1L << 30)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " GB"
        : (bytes / (double)(1L << 20)).ToString(bytes < 10L << 20 ? "0.0" : "0", System.Globalization.CultureInfo.InvariantCulture) + " MB";

    public static string Sha256Of(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
