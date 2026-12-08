using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TopstToolkit.Core.Components;

namespace TopstToolkit.Core.Board;

/// <summary>
/// A program the board page's 유틸리티 tab can put on the board when the user asks for it (design §5.10,
/// <c>engine\board\utilities.json</c>): from its official source, checked on the PC, into its own folder under
/// <c>/opt/topst-toolkit</c>, with its commands in <c>/usr/bin</c> where the board has none of its own.
/// </summary>
public sealed class BoardUtilitySpec
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("title")] public string Title { get; init; } = "";
    /// <summary>The name with its particles, for the screen's sentences ("파이썬을 받지 못했어요", "파이썬이 돌지 않아요").</summary>
    [JsonPropertyName("name")] public BoardUtilityName Name { get; init; } = new();
    [JsonPropertyName("version")] public string Version { get; init; } = "";
    /// <summary>Its folder under the catalog's root: <c>python</c> → <c>/opt/topst-toolkit/python</c>.</summary>
    [JsonPropertyName("folder")] public string Folder { get; init; } = "";
    /// <summary>The program in the folder that the commands point to: <c>bin/python3.12</c>.</summary>
    [JsonPropertyName("program")] public string Program { get; init; } = "";
    /// <summary>Its commands in <c>/usr/bin</c>, most specific first (<c>python3.12</c>, <c>python3</c>).</summary>
    [JsonPropertyName("commands")] public string[] Commands { get; init; } = [];
    /// <summary>About what it takes on the board once unpacked: what the screen says before the install.</summary>
    [JsonPropertyName("installedBytes")] public long InstalledBytes { get; init; }
    [JsonPropertyName("download")] public DownloadSpec Download { get; init; } = new();
}

public sealed class BoardUtilityName
{
    [JsonPropertyName("object")] public string Object { get; init; } = "";
    [JsonPropertyName("subject")] public string Subject { get; init; } = "";
}

/// <summary><c>engine\board\utilities.json</c>: what the 유틸리티 tab offers.</summary>
public sealed class BoardUtilityCatalog
{
    public const string FileName = "utilities.json";

    /// <summary>The app's own folder on the board; nothing outside it but the command links in <c>/usr/bin</c>.</summary>
    [JsonPropertyName("root")] public string Root { get; init; } = "/opt/topst-toolkit";
    [JsonPropertyName("utilities")] public List<BoardUtilitySpec> Utilities { get; init; } = [];
    /// <summary>ONNX Runtime with the NPU execution provider, for the app's Python (null in a catalog without it).</summary>
    [JsonPropertyName("onnxRuntime")] public BoardOrtSpec? OnnxRuntime { get; init; }

    public BoardUtilitySpec Get(string id) =>
        Utilities.FirstOrDefault(u => u.Id == id) ?? throw new KeyNotFoundException($"no board utility '{id}'");

    /// <summary><c>/opt/topst-toolkit/python</c>.</summary>
    public string FolderOf(BoardUtilitySpec utility) => Root.TrimEnd('/') + "/" + utility.Folder;

    /// <summary><c>/opt/topst-toolkit/ort</c>.</summary>
    public string FolderOf(BoardOrtSpec ort) => Root.TrimEnd('/') + "/" + ort.Folder;

    /// <summary>
    /// The NPU execution provider's library on the board, which a program registers with ONNX Runtime:
    /// <c>/opt/topst-toolkit/ort/telechips_ndolphin_ep/libtelechips_ndolphin_ep.so</c>. Null in a catalog without ONNX Runtime.
    /// </summary>
    [JsonIgnore]
    public string? OrtLibraryPath => OnnxRuntime is { } ort ? FolderOf(ort) + "/" + BoardOrtPackage.Name + "/" + BoardOrtPackage.LibraryName : null;

    /// <summary>The catalog next to the helper scripts: <c>engine\board\utilities.json</c>.</summary>
    public static string PathIn(string helpersDir) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(helpersDir))!, "board", FileName);

    private static readonly Regex Name = new("^[A-Za-z0-9._-]+$");
    private static readonly Regex RelativePath = new("^[A-Za-z0-9._-]+(/[A-Za-z0-9._-]+)*$");

    /// <summary>Reads and checks the catalog: names that go into the board's shell must be plain.</summary>
    public static BoardUtilityCatalog Load(string path)
    {
        var catalog = JsonSerializer.Deserialize<BoardUtilityCatalog>(File.ReadAllText(path))
                      ?? throw new InvalidDataException("empty board utility catalog: " + path);
        if (!Regex.IsMatch(catalog.Root, "^/[A-Za-z0-9._/-]+$") || catalog.Root.Contains(".."))
            throw new InvalidDataException("unsafe board root: " + catalog.Root);
        foreach (var u in catalog.Utilities)
        {
            if (!Name.IsMatch(u.Id) || !Name.IsMatch(u.Folder) || u.Folder.StartsWith('.') || !RelativePath.IsMatch(u.Program)
                || u.Program.Split('/').Contains("..") || u.Commands.Length == 0 || !u.Commands.All(c => Name.IsMatch(c) && !c.StartsWith('.'))
                || !Regex.IsMatch(u.Download.Sha256, "^[0-9a-fA-F]{64}$") || !u.Download.Url.StartsWith("https://", StringComparison.Ordinal))
                throw new InvalidDataException($"board utility '{u.Id}' is not well formed");
        }
        if (catalog.OnnxRuntime is { } ort)
        {
            // it goes into the Python of a utility of this catalog, into a folder of its own, from wheels with plain names
            if (!Name.IsMatch(ort.Folder) || ort.Folder.StartsWith('.') || !Regex.IsMatch(ort.Version, "^[0-9]+([.][0-9]+)+$")
                || catalog.Utilities.All(u => u.Id != ort.Python) || catalog.Utilities.Any(u => u.Folder == ort.Folder)
                || ort.Downloads.Count == 0 || !ort.Downloads.All(BoardOrtSpec.IsWheel)
                || ort.Downloads.Select(d => d.FileName).Distinct(StringComparer.Ordinal).Count() != ort.Downloads.Count)
                throw new InvalidDataException("the board's ONNX Runtime is not well formed");
        }
        return catalog;
    }
}

/// <summary>What the board has of one utility, read over SSH.</summary>
public sealed record BoardUtilityState
{
    public bool Installed { get; init; }
    /// <summary>What its program says (<c>3.12.16</c>).</summary>
    public string? Version { get; init; }
    public DateTimeOffset? InstalledAt { get; init; }
    public long Bytes { get; init; }
    /// <summary>Its commands in <c>/usr/bin</c> that point to it.</summary>
    public IReadOnlyList<string> Commands { get; init; } = [];
    /// <summary>Commands of its name the board has of its own (<c>python3</c> → <c>Python 3.10.13</c>); the app leaves them alone.</summary>
    public IReadOnlyDictionary<string, string> BoardCommands { get; init; } = new Dictionary<string, string>();
    /// <summary>Free space of the board's root file system and of <c>/tmp</c>.</summary>
    public long FreeBytes { get; init; }
    public long TempFreeBytes { get; init; }

    /// <summary>The command the user types for it: the shortest one that is the app's (<c>python3</c>, else <c>python3.12</c>).</summary>
    public string? Command(BoardUtilitySpec utility) =>
        utility.Commands.Reverse().FirstOrDefault(c => Commands.Contains(c));

    /// <summary>
    /// The command it will get: <c>python3</c> unless the board has a <c>python3</c> of its own. None where the board
    /// has every one of its names: the app leaves them alone (<see cref="BoardUtilityInstaller.PlaceScript"/>).
    /// </summary>
    public string? PlannedCommand(BoardUtilitySpec utility) =>
        utility.Commands.Reverse().FirstOrDefault(c => !BoardCommands.ContainsKey(c));

    /// <summary>Parses what <see cref="BoardUtilityInstaller.ReadScript"/> prints.</summary>
    public static BoardUtilityState Parse(string text)
    {
        bool installed = false;
        string? version = null;
        DateTimeOffset? at = null;
        long bytes = 0, free = 0, tempFree = 0;
        var commands = new List<string>();
        var board = new Dictionary<string, string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var eq = line.IndexOf('=');
            if (eq <= 0)
                continue;
            var (key, value) = (line[..eq], line[(eq + 1)..].Trim());
            switch (key)
            {
                case "installed":
                    installed = value == "1";
                    break;
                case "version":
                    version = value.StartsWith("Python ", StringComparison.Ordinal) ? value["Python ".Length..] : value;
                    break;
                case "kb":
                    bytes = long.TryParse(value, out var kb) ? kb * 1024 : 0;
                    break;
                case "manifest":
                    try
                    {
                        using var doc = JsonDocument.Parse(value);
                        if (doc.RootElement.TryGetProperty("installed", out var when)
                            && DateTimeOffset.TryParse(when.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                            at = parsed;
                    }
                    catch (JsonException)
                    {
                    }
                    break;
                case "ours":
                    commands.Add(value);
                    break;
                case "board":
                    var space = value.IndexOf(' ');
                    board[space < 0 ? value : value[..space]] = space < 0 ? "" : value[(space + 1)..].Trim();
                    break;
                case "free":
                    free = long.TryParse(value, out var f) ? f * 1024 : 0;
                    break;
                case "tmpfree":
                    tempFree = long.TryParse(value, out var t) ? t * 1024 : 0;
                    break;
            }
        }
        return new BoardUtilityState
        {
            Installed = installed, Version = version, InstalledAt = at, Bytes = bytes,
            Commands = commands, BoardCommands = board, FreeBytes = free, TempFreeBytes = tempFree,
        };
    }
}

/// <summary>How far an install is: <c>download</c>, <c>upload</c> (bytes), <c>unpack</c>, <c>check</c>.</summary>
public sealed record BoardUtilityProgress(string Step, long Done = 0, long Total = 0, bool Cached = false);

/// <summary>Why an install or a removal stopped, in the screen's words (stage: download, space, upload, unpack, check, remove).</summary>
public sealed class BoardUtilityException(string stage, string title, string help, string? detail = null, Exception? inner = null)
    : Exception(title, inner)
{
    public string Stage { get; } = stage;
    public string Help { get; } = help;
    public string? Detail { get; } = detail;
}

/// <summary>
/// Puts a utility on the board and takes it off again (design §5.10, docs/mockups/mockup-board-python.html):
/// the file comes from the PC (fetched and checked there), goes through ssh into <c>/tmp/topst-upload</c>, is checked
/// again and unpacked into a new folder, has to run, and only then takes the place of the old one. Command links go
/// into <c>/usr/bin</c> only where the board has no command of that name of its own, and only links to the app's
/// folder are ever removed. Nothing else on the board changes.
/// </summary>
public sealed class BoardUtilityInstaller(SshClient ssh, BoardUtilityCatalog catalog)
{
    public const string UploadFolder = "/tmp/topst-upload";

    /// <summary>The manifest on the board reads as written ("+09:00", not "+09:00"); its values are ASCII and the shell quotes them.</summary>
    private static readonly JsonSerializerOptions ManifestJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public SshClient Ssh { get; } = ssh;
    public BoardUtilityCatalog Catalog { get; } = catalog;

    /// <summary>Where the PC keeps downloaded board utilities: <c>&lt;workspace&gt;\downloads\board</c>.</summary>
    public static string DownloadFolderIn(string workspaceDownloads) => Path.Combine(workspaceDownloads, "board");

    /// <summary>The file when this PC downloaded it before (and it still has the right hash); null otherwise.</summary>
    public static async Task<string?> DownloadedAsync(BoardUtilitySpec utility, string folder, CancellationToken ct = default)
    {
        var path = Path.Combine(folder, utility.Download.FileName);
        return await ComponentInstaller.MatchesAsync(path, utility.Download, ct).ConfigureAwait(false) ? path : null;
    }

    /// <summary>The utility's file from its official source, checked; one downloaded before is used again.</summary>
    public static async Task<string> FetchAsync(ComponentInstaller installer, BoardUtilitySpec utility, string folder,
        IProgress<BoardUtilityProgress>? progress, CancellationToken ct)
    {
        if (await DownloadedAsync(utility, folder, ct).ConfigureAwait(false) is { } cached)
        {
            progress?.Report(new BoardUtilityProgress("download", utility.Download.Bytes, utility.Download.Bytes, Cached: true));
            return cached;
        }
        var relay = progress is null ? null : new Progress<ComponentProgress>(p =>
            progress.Report(new BoardUtilityProgress("download", p.Done ?? 0, p.Total ?? utility.Download.Bytes)));
        try
        {
            return await installer.FetchAsync("board-" + utility.Id, utility.Download, relay, ct, folder).ConfigureAwait(false);
        }
        catch (ComponentDownloadMismatchException e)
        {
            throw new BoardUtilityException("download", "받은 파일이 공식 파일과 달라요", "받은 파일을 지웠어요. 다시 시도하면 처음부터 받아요.", $"SHA-256 {e.ActualSha256}", e);
        }
        catch (HttpRequestException e)
        {
            throw new BoardUtilityException("download", $"{utility.Name.Object} 받지 못했어요",
                "인터넷 연결을 확인하고 다시 시도해 주세요. 받던 부분부터 이어서 받아요.", e.Message, e);
        }
        catch (IOException e)
        {
            throw new BoardUtilityException("download", "받은 파일을 이 PC에 저장하지 못했어요", "저장 공간과 작업 폴더를 확인해 주세요.", e.Message, e);
        }
    }

    /// <summary>The shell script that tells what the board has of a utility (key=value lines, <see cref="BoardUtilityState.Parse"/>).</summary>
    public string ReadScript(BoardUtilitySpec utility)
    {
        var folder = Catalog.FolderOf(utility);
        var b = new StringBuilder();
        b.Append("d=").Append(SshClient.Quote(folder)).Append('\n');
        b.Append("p=\"$d/").Append(utility.Program).Append("\"\n");
        b.Append("if [ -x \"$p\" ]; then\n");
        b.Append("  echo installed=1\n");
        b.Append("  echo \"version=$(\"$p\" --version 2>&1 | head -n 1)\"\n");
        b.Append("  echo \"kb=$(du -sk \"$d\" 2>/dev/null | cut -f1)\"\n");
        b.Append("  [ -f \"$d/.topst.json\" ] && echo \"manifest=$(tr -d '\\n' < \"$d/.topst.json\")\"\n");
        b.Append("fi\n");
        b.Append("for c in ").Append(string.Join(' ', utility.Commands)).Append("; do\n");
        b.Append("  f=\"/usr/bin/$c\"\n");
        b.Append("  if [ -e \"$f\" ] || [ -L \"$f\" ]; then\n");
        b.Append("    t=$(readlink -f \"$f\" 2>/dev/null)\n");
        b.Append("    case \"$t\" in \"$d\"/*) echo \"ours=$c\" ;; *) echo \"board=$c $(\"$f\" --version 2>&1 | head -n 1)\" ;; esac\n");
        b.Append("  fi\n");
        b.Append("done\n");
        b.Append("echo \"free=$(df -Pk / | awk 'NR==2 {print $4}')\"\n");
        b.Append("echo \"tmpfree=$(df -Pk /tmp | awk 'NR==2 {print $4}')\"\n");
        return b.ToString();
    }

    public async Task<BoardUtilityState> ReadAsync(BoardUtilitySpec utility, CancellationToken ct = default)
    {
        var result = await Ssh.RunAsync("sh -s", Encoding.UTF8.GetBytes(ReadScript(utility)), TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        return BoardUtilityState.Parse(result.StdOut);
    }

    /// <summary>Space the install needs: the file in <c>/tmp</c>, and the unpacked folder (twice while the old one is still there).</summary>
    public static (long Root, long Temp) SpaceNeeded(BoardUtilitySpec utility, BoardUtilityState state) =>
        (utility.InstalledBytes + (state.Installed ? state.Bytes : 0) + 8L * 1024 * 1024, utility.Download.Bytes + 1024 * 1024);

    /// <summary>
    /// Installs a file the PC fetched (<see cref="FetchAsync"/>) on the board. The board is left as it was when it fails:
    /// the half-unpacked folder and the uploaded file are removed, an installed version stays.
    /// </summary>
    public async Task<BoardUtilityState> InstallAsync(BoardUtilitySpec utility, string file, IProgress<BoardUtilityProgress>? progress = null,
        CancellationToken ct = default)
    {
        var before = await ReadAsync(utility, ct).ConfigureAwait(false);
        var (root, temp) = SpaceNeeded(utility, before);
        if (before.FreeBytes > 0 && before.FreeBytes < root)
            throw new BoardUtilityException("space", "보드 저장 공간이 부족해요",
                $"약 {BoardAgent.Mb(root)} 필요 · {BoardAgent.Mb(before.FreeBytes)} 남음. 보드에서 파일을 지운 뒤 다시 시도해 주세요.");
        if (before.TempFreeBytes > 0 && before.TempFreeBytes < temp)
            throw new BoardUtilityException("space", "보드의 임시 폴더(/tmp)가 모자라요",
                $"약 {BoardAgent.Mb(temp)} 필요 · {BoardAgent.Mb(before.TempFreeBytes)} 남음. 보드를 다시 시작하면 비워져요.");

        var remote = $"{UploadFolder}/{utility.Id}.tar.gz";
        try
        {
            var size = new FileInfo(file).Length;
            progress?.Report(new BoardUtilityProgress("upload", 0, size));
            await Ssh.UploadStreamAsync(file, remote, new Relay<long>(sent => progress?.Report(new BoardUtilityProgress("upload", sent, size))), ct)
                .ConfigureAwait(false);

            progress?.Report(new BoardUtilityProgress("unpack"));
            var unpack = await RunScriptAsync(UnpackScript(utility, remote), TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
            if (unpack.ExitCode != 0)
                throw unpack.StdOut.Contains("error=hash", StringComparison.Ordinal)
                    ? new BoardUtilityException("upload", "보드로 보낸 파일이 받은 파일과 달라요", "다시 시도해 주세요. 연결이 불안하면 보드와 PC를 같은 공유기에 연결해 주세요.", unpack.StdErr.Trim())
                    : new BoardUtilityException("unpack", "보드에 풀지 못했어요", "보드 저장 공간을 확인하고 다시 시도해 주세요.", (unpack.StdOut + unpack.StdErr).Trim());

            progress?.Report(new BoardUtilityProgress("check"));
            var check = await RunScriptAsync(CheckScript(utility), TimeSpan.FromMinutes(1), ct).ConfigureAwait(false);
            if (check.ExitCode != 0)
                throw new BoardUtilityException("check", $"보드에서 {utility.Name.Subject} 돌지 않아요",
                    "보드 시스템이 달라서일 수 있어요. 자세한 내용은 로그에 있어요.", (check.StdOut + check.StdErr).Trim());

            var manifest = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["id"] = utility.Id, ["version"] = utility.Version, ["sha256"] = utility.Download.Sha256.ToLowerInvariant(),
                ["installed"] = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
            }, ManifestJson);
            var place = await RunScriptAsync(PlaceScript(utility, manifest), TimeSpan.FromMinutes(1), ct).ConfigureAwait(false);
            if (place.ExitCode != 0)
                throw new BoardUtilityException("unpack", "보드에 넣지 못했어요", "다시 시도해 주세요.", (place.StdOut + place.StdErr).Trim());
        }
        catch (Exception e) when (e is BoardUtilityException or BoardException or OperationCanceledException or IOException)
        {
            await CleanUpAsync(utility).ConfigureAwait(false);
            if (e is BoardException board)
                throw new BoardUtilityException("upload", board.Message, "보드가 켜져 있고 연결돼 있는지 확인하고 다시 시도해 주세요.", board.Detail, board);
            throw;
        }
        return await ReadAsync(utility, ct).ConfigureAwait(false);
    }

    /// <summary>Takes the utility off the board: its folder, and the command links that point into it.</summary>
    public async Task<BoardUtilityState> RemoveAsync(BoardUtilitySpec utility, CancellationToken ct = default)
    {
        var result = await RunScriptAsync(RemoveScript(utility), TimeSpan.FromMinutes(1), ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new BoardUtilityException("remove", "보드에서 지우지 못했어요", "다시 시도해 주세요.", (result.StdOut + result.StdErr).Trim());
        return await ReadAsync(utility, ct).ConfigureAwait(false);
    }

    private Task<SshResult> RunScriptAsync(string script, TimeSpan timeout, CancellationToken ct) =>
        Ssh.RunAsync("sh -s", Encoding.UTF8.GetBytes(script), timeout, ct);

    private string Head(BoardUtilitySpec utility) =>
        $"root={SshClient.Quote(Catalog.Root.TrimEnd('/'))}\nname={SshClient.Quote(utility.Folder)}\n";

    /// <summary>Checks the uploaded file again on the board and unpacks it into <c>.new-&lt;name&gt;</c>.</summary>
    public string UnpackScript(BoardUtilitySpec utility, string remoteFile) =>
        Head(utility) +
        $"file={SshClient.Quote(remoteFile)}\n" +
        $"sha={SshClient.Quote(utility.Download.Sha256.ToLowerInvariant())}\n" +
        "if command -v sha256sum >/dev/null 2>&1; then\n" +
        "  echo \"$sha  $file\" | sha256sum -c - >/dev/null 2>&1 || { echo error=hash; exit 3; }\n" +
        "fi\n" +
        "set -e\n" +
        "mkdir -p \"$root\"\n" +
        "rm -rf \"$root/.new-$name\"\n" +
        "mkdir \"$root/.new-$name\"\n" +
        "tar -xzf \"$file\" -C \"$root/.new-$name\"\n" +
        "rm -f \"$file\"\n" +
        "echo unpacked\n";

    /// <summary>The unpacked program has to run (and load the parts a script needs most) before it replaces anything.</summary>
    public string CheckScript(BoardUtilitySpec utility) =>
        Head(utility) +
        "set -e\n" +
        "top=$(ls \"$root/.new-$name\")\n" +
        "[ \"$(echo \"$top\" | wc -l)\" = 1 ]\n" +
        $"p=\"$root/.new-$name/$top/{utility.Program}\"\n" +
        "[ -x \"$p\" ]\n" +
        (utility.Id == "python"
            ? "\"$p\" -c 'import sys, ctypes, json, ssl, sqlite3; print(sys.version.split()[0])'\n"
            : "\"$p\" --version\n");

    /// <summary>Puts the new folder in the old one's place, writes its manifest and links its commands.</summary>
    public string PlaceScript(BoardUtilitySpec utility, string manifestJson) =>
        Head(utility) +
        "set -e\n" +
        "top=$(ls \"$root/.new-$name\")\n" +
        "rm -rf \"$root/.old-$name\"\n" +
        "if [ -d \"$root/$name\" ]; then mv \"$root/$name\" \"$root/.old-$name\"; fi\n" +
        "mv \"$root/.new-$name/$top\" \"$root/$name\"\n" +
        "rm -rf \"$root/.new-$name\" \"$root/.old-$name\"\n" +
        $"printf '%s\\n' {SshClient.Quote(manifestJson)} > \"$root/$name/.topst.json\"\n" +
        $"for c in {string.Join(' ', utility.Commands)}; do\n" +
        "  f=\"/usr/bin/$c\"\n" +
        "  if [ -e \"$f\" ] || [ -L \"$f\" ]; then\n" +
        "    t=$(readlink -f \"$f\" 2>/dev/null || true)\n" +
        "    case \"$t\" in \"$root/$name\"/*) ;; *) continue ;; esac\n" +
        "  fi\n" +
        $"  ln -sfn \"$root/$name/{utility.Program}\" \"$f\"\n" +
        "done\n" +
        $"rmdir {UploadFolder} 2>/dev/null || true\n" +
        "echo placed\n";

    /// <summary>Removes the folder and only the links that point into it; the app's root goes too once it is empty.</summary>
    public string RemoveScript(BoardUtilitySpec utility) =>
        Head(utility) +
        $"for c in {string.Join(' ', utility.Commands)}; do\n" +
        "  f=\"/usr/bin/$c\"\n" +
        "  if [ -L \"$f\" ]; then\n" +
        "    case \"$(readlink \"$f\")\" in \"$root/$name\"/*) rm -f \"$f\" ;; esac\n" +
        "  fi\n" +
        "done\n" +
        "rm -rf \"$root/$name\" \"$root/.new-$name\" \"$root/.old-$name\"\n" +
        "rmdir \"$root\" 2>/dev/null || true\n" +
        "echo removed\n";

    /// <summary>Hands on every report at once, on the thread that makes it (the caller's own progress decides where it lands).</summary>
    private sealed class Relay<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    /// <summary>After a failed or stopped install: the half-unpacked folder and the uploaded file go, an installed version stays.</summary>
    private async Task CleanUpAsync(BoardUtilitySpec utility)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await RunScriptAsync(Head(utility) +
                $"rm -rf \"$root/.new-$name\" {UploadFolder}/{utility.Id}.tar.gz\n" +
                $"rmdir {UploadFolder} 2>/dev/null || true\n" +
                "rmdir \"$root\" 2>/dev/null || true\n", TimeSpan.FromSeconds(20), limit.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is BoardException or OperationCanceledException or IOException)
        {
            // the board went away: the next install starts by removing these
        }
    }
}
