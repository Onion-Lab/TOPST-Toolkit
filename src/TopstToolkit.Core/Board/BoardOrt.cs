using System.Formats.Tar;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TopstToolkit.Core.Components;
using TopstToolkit.Core.Export;

namespace TopstToolkit.Core.Board;

/// <summary>
/// ONNX Runtime with the NPU execution provider, as the board page's 유틸리티 tab offers it (design §11 "ONNX Runtime으로
/// 쓰기", the <c>onnxRuntime</c> section of <c>engine\board\utilities.json</c>): the official wheels of ONNX Runtime and
/// numpy for the app's Python, unpacked into one folder next to the app's own provider package.
/// </summary>
public sealed class BoardOrtSpec
{
    [JsonPropertyName("title")] public string Title { get; init; } = "ONNX Runtime";
    /// <summary>The version of ONNX Runtime the wheel holds; the board has to say the same after the install.</summary>
    [JsonPropertyName("version")] public string Version { get; init; } = "";
    /// <summary>Its folder under the catalog's root: <c>ort</c> → <c>/opt/topst-toolkit/ort</c>.</summary>
    [JsonPropertyName("folder")] public string Folder { get; init; } = "ort";
    /// <summary>The utility whose Python it goes into (<c>python</c>): it has to be on the board first.</summary>
    [JsonPropertyName("python")] public string Python { get; init; } = "python";
    /// <summary>About what it takes on the board once unpacked: what the screen says before the install.</summary>
    [JsonPropertyName("installedBytes")] public long InstalledBytes { get; init; }
    /// <summary>The wheels, from PyPI as they are: ONNX Runtime first, then what it needs to import (numpy).</summary>
    [JsonPropertyName("downloads")] public List<DownloadSpec> Downloads { get; init; } = [];

    [JsonIgnore] public long DownloadBytes => Downloads.Sum(d => d.Bytes);

    private static readonly Regex WheelName = new("^[A-Za-z0-9][A-Za-z0-9._+-]*[.]whl$");

    /// <summary>Whether a download is a wheel with a plain name, an https address and a full SHA-256.</summary>
    internal static bool IsWheel(DownloadSpec download)
    {
        if (!download.Url.StartsWith("https://", StringComparison.Ordinal) || !Regex.IsMatch(download.Sha256, "^[0-9a-fA-F]{64}$"))
            return false;
        try
        {
            return WheelName.IsMatch(download.FileName);
        }
        catch (UriFormatException)
        {
            return false;
        }
    }
}

/// <summary>
/// The NPU execution provider as the app carries it: <c>engine\board\ort\telechips_ndolphin_ep</c>, a Python package
/// with the library built from <c>telechips_ndolphin_ep.c</c> in it (<c>build\board-ep.ps1</c>, for the release).
/// </summary>
public sealed class BoardOrtPackage
{
    /// <summary>The package's name: what a program on the board imports.</summary>
    public const string Name = OrtExample.HelperModule;
    public const string LibraryName = "libtelechips_ndolphin_ep.so";
    /// <summary>The files that go to the board, and nothing else of the folder (no caches).</summary>
    public static readonly IReadOnlyList<string> FileNames = ["__init__.py", "__main__.py", LibraryName];
    private const string VersionMarker = "TOPST-NDOLPHIN-EP-VERSION=";

    private BoardOrtPackage(string folder, string version, string build, IReadOnlyList<string> files)
    {
        Folder = folder;
        Version = version;
        Build = build;
        Files = files;
        Bytes = files.Sum(f => new FileInfo(f).Length);
    }

    public string Folder { get; }
    /// <summary>The package's version: <c>0.3.0</c>.</summary>
    public string Version { get; }
    /// <summary>What the library says it was built from: <c>0.3.0+ec368235d722</c>.</summary>
    public string Build { get; }
    public IReadOnlyList<string> Files { get; }
    public long Bytes { get; }

    /// <summary>The package next to the helper scripts: <c>engine\board\ort\telechips_ndolphin_ep</c>.</summary>
    public static string FolderIn(string helpersDir) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(helpersDir))!, "board", "ort", Name);

    public static BoardOrtPackage Load(string helpersDir) => LoadFolder(FolderIn(helpersDir));

    /// <summary>Reads and checks the package: all of its files, and a library for the board of the package's own version.</summary>
    /// <exception cref="FileNotFoundException">A file is missing (a checkout whose library has not been built).</exception>
    /// <exception cref="InvalidDataException">The library is not one for the board, or not of the package's version.</exception>
    public static BoardOrtPackage LoadFolder(string folder)
    {
        var files = FileNames.Select(n => Path.Combine(folder, n)).ToList();
        foreach (var file in files)
            if (!File.Exists(file))
                throw new FileNotFoundException("the NPU execution provider is not complete: " + file, file);
        var match = Regex.Match(File.ReadAllText(files[0]), "^__version__ = \"([0-9]+[.][0-9]+[.][0-9]+)\"\\s*$", RegexOptions.Multiline);
        if (!match.Success)
            throw new InvalidDataException("no __version__ in " + files[0]);
        var version = match.Groups[1].Value;
        var library = File.ReadAllBytes(files[2]);
        // an ELF file for AArch64 (e_machine 183)
        if (library.Length < 64 || library[0] != 0x7F || library[1] != (byte)'E' || library[2] != (byte)'L' || library[3] != (byte)'F'
            || BitConverter.ToUInt16(library, 18) != 183)
            throw new InvalidDataException(LibraryName + " is not a library for the board");
        var build = Marked(library);
        if (build is null || !build.StartsWith(version + "+", StringComparison.Ordinal))
            throw new InvalidDataException($"{LibraryName} says version {build ?? "nothing"}, the package is {version}: build it again (build\\board-ep.ps1)");
        return new BoardOrtPackage(folder, version, build, files);
    }

    /// <summary>The text after the version marker in the library, up to its NUL.</summary>
    private static string? Marked(byte[] library)
    {
        var at = library.AsSpan().IndexOf(Encoding.ASCII.GetBytes(VersionMarker));
        if (at < 0)
            return null;
        var rest = library.AsSpan(at + VersionMarker.Length);
        var end = rest.IndexOf((byte)0);
        return end is > 0 and < 64 ? Encoding.ASCII.GetString(rest[..end]) : null;
    }
}

/// <summary>What the board has of ONNX Runtime, read over SSH (nothing of it is started for that).</summary>
public sealed record BoardOrtState
{
    /// <summary>The app's Python is on the board.</summary>
    public bool HasPython { get; init; }
    /// <summary>The folder is there, with its manifest, ONNX Runtime and the provider package.</summary>
    public bool Installed { get; init; }
    /// <summary>The app's Python finds the folder (its <c>.pth</c> file names it).</summary>
    public bool Linked { get; init; }
    /// <summary>A program on the board can use it.</summary>
    public bool Usable => HasPython && Installed && Linked;
    /// <summary>
    /// The app's Python registers the NPU execution provider when a program imports onnxruntime (the third line of the
    /// <c>.pth</c> file, provider 0.4.0 and newer), so a program only names the provider. An install from before needs
    /// a line of the program's own for that, which the app's examples no longer have: 보드 › 유틸리티 offers to update it.
    /// </summary>
    public bool Auto { get; init; }
    /// <summary>What ONNX Runtime said when it was installed (<c>1.32.0</c>).</summary>
    public string? Version { get; init; }
    public string? Numpy { get; init; }
    /// <summary>The provider package (<c>0.3.0</c>) and its library (<c>0.3.0+ec368235d722</c>).</summary>
    public string? Provider { get; init; }
    public string? Library { get; init; }
    /// <summary>The NPUs the provider saw when it was installed.</summary>
    public IReadOnlyList<int> Npus { get; init; } = [];
    public DateTimeOffset? InstalledAt { get; init; }
    public long Bytes { get; init; }
    /// <summary>Free space where the app's folder is.</summary>
    public long FreeBytes { get; init; }

    /// <summary>Parses what <see cref="BoardOrtInstaller.ReadScript"/> prints (and the lines other scripts put before it).</summary>
    public static BoardOrtState Parse(string text)
    {
        bool python = false, installed = false, linked = false, auto = false;
        string? version = null, numpy = null, provider = null, library = null;
        var npus = new List<int>();
        DateTimeOffset? at = null;
        long bytes = 0, free = 0;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var eq = line.IndexOf('=');
            if (eq <= 0)
                continue;
            var (key, value) = (line[..eq], line[(eq + 1)..].Trim());
            switch (key)
            {
                case "python":
                    python = value == "1";
                    break;
                case "installed":
                    installed = value == "1";
                    break;
                case "linked":
                    linked = value == "1";
                    break;
                case "auto":
                    auto = value == "1";
                    break;
                case "kb":
                    bytes = long.TryParse(value, out var kb) ? kb * 1024 : 0;
                    break;
                case "free":
                    free = long.TryParse(value, out var f) ? f * 1024 : 0;
                    break;
                case "manifest":
                    try
                    {
                        using var doc = JsonDocument.Parse(value);
                        var root = doc.RootElement;
                        version = Text(root, "version");
                        if (Text(root, "installed") is { } when
                            && DateTimeOffset.TryParse(when, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                            at = parsed;
                        if (root.TryGetProperty("check", out var check) && check.ValueKind == JsonValueKind.Object)
                        {
                            version = Text(check, "onnxruntime") ?? version;
                            numpy = Text(check, "numpy");
                            provider = Text(check, "package");
                            library = Text(check, "library");
                            if (check.TryGetProperty("npu", out var list) && list.ValueKind == JsonValueKind.Array)
                                npus.AddRange(list.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.Number).Select(n => n.GetInt32()));
                        }
                    }
                    catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
                    {
                        // a manifest that does not read is no reason to fail: the folder is still there
                    }
                    break;
            }
        }
        return new BoardOrtState
        {
            HasPython = python, Installed = installed, Linked = linked, Auto = linked && auto, Version = version, Numpy = numpy, Provider = provider,
            Library = library, Npus = npus, InstalledAt = at, Bytes = bytes, FreeBytes = free,
        };
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}

/// <summary>What goes to the board in one stream: the wheels as they are and the provider package's files (a tar, not compressed).</summary>
public sealed record BoardOrtUpload(string File, long Bytes, IReadOnlyList<(string Name, string Sha256)> Members);

/// <summary>
/// Puts ONNX Runtime and the NPU execution provider on the board and takes them off again (design §11 "ONNX Runtime으로
/// 쓰기", docs/mockups/mockup-onnxruntime.html ③–⑥). The wheels come from the PC (fetched from PyPI and checked there)
/// and go through ssh straight into the app's Python on the board, which checks each file's SHA-256 again and unpacks it
/// into a new folder; ONNX Runtime then has to load the provider and the provider has to see the NPU (no model, the NPU
/// is not started) before the folder takes the place of an old one. A <c>.pth</c> file in the app's Python makes the
/// folder known to it and turns ONNX Runtime's telemetry (usage data for Microsoft) off by default. Nothing outside the
/// app's folder changes; the board's own Python and ONNX Runtime are never touched, and neither pip nor apt is used.
/// </summary>
public sealed class BoardOrtInstaller
{
    /// <summary>The file in the app's Python that names the folder: <c>site-packages/topst-ort.pth</c>.</summary>
    public const string LinkName = "topst-ort.pth";
    /// <summary>Where the check on the board keeps its home while it runs (removed when it ends).</summary>
    public const string CheckFolder = "/tmp/topst-ort-check";
    /// <summary>ONNX Runtime 1.32 and newer send usage data to Microsoft unless this is 1 when they start (their Privacy.md).</summary>
    public const string TelemetrySwitch = "ORT_DISABLE_TELEMETRY";

    /// <summary>
    /// The second line of the <c>.pth</c> file: Python runs a line that starts with "import" when it starts, so every
    /// program of the app's Python has the switch set before it can import onnxruntime. A program that set the variable
    /// itself keeps its choice.
    /// </summary>
    public const string LinkLine = "import os; os.environ.setdefault(\"" + TelemetrySwitch + "\", \"1\")";

    /// <summary>
    /// The third line of the <c>.pth</c> file: the provider package waits for the program's <c>import onnxruntime</c>
    /// and registers the provider then, so a program only names it (the user's request of 2026-12-08: no
    /// <c>register_execution_provider_library</c> line in a program). Only while the package's folder is there: a
    /// folder removed by hand would otherwise make Python report this line at every start.
    /// </summary>
    /// <param name="folder">The folder the package is in: <c>/opt/topst-toolkit/ort</c>.</param>
    public static string AutoLineFor(string folder) =>
        $"import os; os.path.isdir({OrtExample.Quoted(folder.TrimEnd('/') + "/" + BoardOrtPackage.Name)}) and " +
        $"__import__({OrtExample.Quoted(BoardOrtPackage.Name)}).register_on_import()";

    /// <summary><see cref="AutoLineFor"/> of this catalog's folder.</summary>
    public string AutoLine => AutoLineFor(Folder);

    private static readonly JsonSerializerOptions ManifestJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public BoardOrtInstaller(SshClient ssh, BoardUtilityCatalog catalog)
    {
        Ssh = ssh;
        Catalog = catalog;
        Spec = catalog.OnnxRuntime ?? throw new InvalidDataException("the board utility catalog has no ONNX Runtime");
        Python = catalog.Get(Spec.Python);
    }

    public SshClient Ssh { get; }
    public BoardUtilityCatalog Catalog { get; }
    public BoardOrtSpec Spec { get; }
    /// <summary>The app's Python it goes into.</summary>
    public BoardUtilitySpec Python { get; }

    /// <summary><c>/opt/topst-toolkit/ort</c>.</summary>
    public string Folder => Catalog.FolderOf(Spec);

    // ---------------------------------------------------------------- on the PC

    /// <summary>Whether this PC downloaded every wheel before (and they still have the right hashes).</summary>
    public static async Task<bool> DownloadedAsync(BoardOrtSpec spec, string folder, CancellationToken ct = default)
    {
        foreach (var download in spec.Downloads)
            if (!await ComponentInstaller.MatchesAsync(Path.Combine(folder, download.FileName), download, ct).ConfigureAwait(false))
                return false;
        return spec.Downloads.Count > 0;
    }

    /// <summary>The wheels from PyPI, checked, in the catalog's order; ones downloaded before are used again.</summary>
    public static async Task<IReadOnlyList<string>> FetchAsync(ComponentInstaller installer, BoardOrtSpec spec, string folder,
        IProgress<BoardUtilityProgress>? progress, CancellationToken ct)
    {
        var total = spec.DownloadBytes;
        long before = 0;
        var fetched = false;
        var files = new List<string>();
        foreach (var download in spec.Downloads)
        {
            var path = Path.Combine(folder, download.FileName);
            if (await ComponentInstaller.MatchesAsync(path, download, ct).ConfigureAwait(false))
                files.Add(path);
            else
            {
                fetched = true;
                var start = before;
                var relay = progress is null ? null : new Relay<ComponentProgress>(p =>
                {
                    if (p.Done is { } done)
                        progress.Report(new BoardUtilityProgress("download", Math.Min(total - 1, start + done), total));
                });
                try
                {
                    files.Add(await installer.FetchAsync("board-ort", download, relay, ct, folder).ConfigureAwait(false));
                }
                catch (ComponentDownloadMismatchException e)
                {
                    throw new BoardUtilityException("download", "받은 파일이 공식 파일과 달라요", "받은 파일을 지웠어요. 다시 시도하면 처음부터 받아요.",
                        $"{download.FileName} SHA-256 {e.ActualSha256}", e);
                }
                catch (HttpRequestException e)
                {
                    throw new BoardUtilityException("download", "ONNX Runtime을 받지 못했어요",
                        "인터넷 연결을 확인하고 다시 시도해 주세요. 받던 부분부터 이어서 받아요.", e.Message, e);
                }
                catch (IOException e)
                {
                    throw new BoardUtilityException("download", "받은 파일을 이 PC에 저장하지 못했어요", "저장 공간과 작업 폴더를 확인해 주세요.", e.Message, e);
                }
            }
            before += download.Bytes;
        }
        progress?.Report(new BoardUtilityProgress("download", total, total, Cached: !fetched));
        return files;
    }

    /// <summary>
    /// Writes what the board gets as one tar: the wheels under their own names, then the package's files. The board is
    /// told the hash of every member: the catalog's for a wheel (the official file's), the file's own for the package.
    /// </summary>
    public static BoardOrtUpload WriteUpload(BoardOrtSpec spec, BoardOrtPackage package, IReadOnlyList<string> wheels, string file)
    {
        if (wheels.Count != spec.Downloads.Count)
            throw new ArgumentException("one file for each download of the catalog", nameof(wheels));
        var members = new List<(string Name, string Sha256)>();
        using (var output = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        using (var tar = new TarWriter(output, TarEntryFormat.Ustar, leaveOpen: false))
        {
            for (var i = 0; i < wheels.Count; i++)
            {
                Add(tar, spec.Downloads[i].FileName, wheels[i]);
                members.Add((spec.Downloads[i].FileName, spec.Downloads[i].Sha256.ToLowerInvariant()));
            }
            foreach (var path in package.Files)
            {
                var name = BoardOrtPackage.Name + "/" + Path.GetFileName(path);
                members.Add((name, Add(tar, name, path)));
            }
        }
        return new BoardOrtUpload(file, new FileInfo(file).Length, members);

        static string Add(TarWriter tar, string name, string path)
        {
            using var data = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            var sha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            data.Position = 0;
            tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, name)
            {
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
                ModificationTime = DateTimeOffset.UnixEpoch,
                DataStream = data,
            });
            return sha256;
        }
    }

    // ---------------------------------------------------------------- the board's scripts

    /// <summary>The names every script starts with: the app's folder, this folder's name, the app's Python.</summary>
    private string Head() =>
        $"root={SshClient.Quote(Catalog.Root.TrimEnd('/'))}\nname={SshClient.Quote(Spec.Folder)}\n" +
        $"pyhome=\"$root/{Python.Folder}\"\npy=\"$pyhome/{Python.Program}\"\n";

    /// <summary>
    /// What the app's Python on the board does with the stream: every member has to be one it was told about, with the
    /// SHA-256 it was told; a wheel is unpacked from memory, a file of the package is written as it is. Nothing is kept
    /// in <c>/tmp</c>. Arguments: the new folder, then name and hash of each member.
    /// </summary>
    public static readonly string ReceiveCode = Lf("""
        import hashlib, io, os, sys, tarfile, zipfile
        target = sys.argv[1]
        want = dict(zip(sys.argv[2::2], sys.argv[3::2]))
        seen = set()
        with tarfile.open(fileobj=sys.stdin.buffer, mode="r|") as tar:
            for member in tar:
                name = member.name
                if not member.isfile() or name not in want or name in seen:
                    print("error=content " + name)
                    sys.exit(8)
                data = tar.extractfile(member).read()
                if hashlib.sha256(data).hexdigest() != want[name]:
                    print("error=hash " + name)
                    sys.exit(3)
                seen.add(name)
                if name.endswith(".whl"):
                    with zipfile.ZipFile(io.BytesIO(data)) as wheel:
                        wheel.extractall(target)
                else:
                    path = os.path.join(target, name)
                    os.makedirs(os.path.dirname(path), exist_ok=True)
                    with open(path, "wb") as fp:
                        fp.write(data)
                del data
        missing = sorted(set(want) - seen)
        if missing:
            print("error=content missing " + " ".join(missing))
            sys.exit(8)
        print("unpacked")
        """);

    /// <summary>
    /// The check of a new folder, with nothing else on Python's path: ONNX Runtime of the catalog's version loads the
    /// provider, the provider sees the NPU, and ONNX Runtime started with its telemetry off. One JSON line; exit code 0
    /// when all of it holds. Arguments: the folder, the version of ONNX Runtime.
    /// </summary>
    public static readonly string CheckCode = Lf("""
        import json, sys
        sys.path.insert(0, sys.argv[1])
        import telechips_ndolphin_ep
        from telechips_ndolphin_ep.__main__ import report
        answer = report()
        if answer.get("ok") and answer.get("onnxruntime") != sys.argv[2]:
            answer["ok"] = False
            answer["problem"] = "this is ONNX Runtime %s, not %s" % (answer.get("onnxruntime"), sys.argv[2])
        if answer.get("ok") and answer.get("telemetry") != "off":
            answer["ok"] = False
            answer["problem"] = "ONNX Runtime started with its telemetry on"
        print(json.dumps(answer, sort_keys=True))
        sys.exit(0 if answer["ok"] else 1)
        """);

    /// <summary>
    /// What the app's Python says once the folder is linked, started the way a program of the customer starts it: where
    /// it finds the package, what the telemetry switch is before anything was imported, and whether importing
    /// onnxruntime is enough for the provider ("auto"; "manual" when the program would have to register it).
    /// </summary>
    public static readonly string LinkCode = Lf("""
        import os
        before = os.environ.get("ORT_DISABLE_TELEMETRY")
        import telechips_ndolphin_ep as package
        import onnxruntime as ort
        auto = any(device.ep_name == package.EP_NAME for device in ort.get_ep_devices())
        print(os.path.dirname(os.path.abspath(package.__file__)), before, "auto" if auto else "manual")
        """);

    private static string Lf(string text) => text.ReplaceLineEndings("\n");

    /// <summary>What <see cref="ReadScript"/> prints, also at the end of the scripts that change the board (one connection less).</summary>
    private const string ReadBody =
        "d=\"$root/$name\"\n" +
        "[ -x \"$py\" ] && echo python=1\n" +
        "if [ -f \"$d/.topst.json\" ] && [ -d \"$d/onnxruntime\" ] && [ -f \"$d/" + BoardOrtPackage.Name + "/" + BoardOrtPackage.LibraryName + "\" ]; then\n" +
        "  echo installed=1\n" +
        "  echo \"manifest=$(tr -d '\\n' < \"$d/.topst.json\")\"\n" +
        "  echo \"kb=$(du -sk \"$d\" 2>/dev/null | cut -f1)\"\n" +
        "fi\n" +
        "for f in \"$pyhome\"/lib/python3*/site-packages/" + LinkName + "; do\n" +
        "  [ -f \"$f\" ] && [ \"$(head -n 1 \"$f\")\" = \"$d\" ] && echo linked=1 && grep -q register_on_import \"$f\" && echo auto=1\n" +
        "done\n" +
        "t=\"$root\"; [ -d \"$t\" ] || t=/\n" +
        "echo \"free=$(df -Pk \"$t\" | awk 'NR==2 {print $4}')\"\n";

    /// <summary>The shell script that tells what the board has (key=value lines, <see cref="BoardOrtState.Parse"/>). It starts nothing.</summary>
    public string ReadScript() => Head() + ReadBody;

    /// <summary>
    /// Takes the stream (<see cref="WriteUpload"/>) on its stdin and unpacks it into <c>.new-&lt;name&gt;</c> with the
    /// app's Python, which runs alone: no site packages, no environment (<c>-I -S</c>). Run as <c>sh -c</c>.
    /// </summary>
    public string ReceiveScript(BoardOrtUpload upload) =>
        Head() +
        "[ -x \"$py\" ] || { echo error=python; exit 4; }\n" +
        "rm -rf \"$root/.new-$name\"\n" +
        "mkdir -p \"$root/.new-$name\" || { echo error=folder; exit 7; }\n" +
        $"\"$py\" -I -S -c {SshClient.Quote(ReceiveCode)} \"$root/.new-$name\"" +
        string.Concat(upload.Members.Select(m => " " + SshClient.Quote(m.Name) + " " + SshClient.Quote(m.Sha256))) + "\n" +
        "code=$?\n" +
        "[ \"$code\" = 0 ] || rm -rf \"$root/.new-$name\"\n" +
        "exit $code\n";

    /// <summary>
    /// Checks the new folder, and only then puts it in the old one's place, writes its manifest (with what the check
    /// said) and links it to the app's Python; the link has to work too (the package found, telemetry off, the provider
    /// registered by importing onnxruntime), or what was there before comes back, its <c>.pth</c> file as well. The
    /// checks run with their home in <c>/tmp</c>, with ONNX Runtime's telemetry off and one thread, and leave nothing
    /// behind. Ends with <see cref="ReadScript"/>'s lines.
    /// </summary>
    /// <param name="manifestHead">The manifest as JSON without its closing brace: the board adds <c>"check"</c>.</param>
    public string PlaceScript(string manifestHead) =>
        Head() +
        "new=\"$root/.new-$name\"\n" +
        "[ -d \"$new/onnxruntime\" ] || { echo error=missing; exit 9; }\n" +
        "ulimit -c 0\n" +
        $"home={CheckFolder}.$$\n" +
        "rm -rf \"$home\"\n" +
        "mkdir -p \"$home\" || { rm -rf \"$new\"; echo error=home; exit 9; }\n" +
        $"(cd \"$home\" && HOME=\"$home\" XDG_CACHE_HOME=\"$home/.cache\" {TelemetrySwitch}=1 OPENBLAS_NUM_THREADS=1 OMP_NUM_THREADS=1 " +
        $"\"$py\" -I -S -c {SshClient.Quote(CheckCode)} \"$new\" {SshClient.Quote(Spec.Version)} > \"$home/out\" 2> \"$home/err\")\n" +
        "code=$?\n" +
        "out=$(tail -n 1 \"$home/out\")\n" +
        "echo \"check=$out\"\n" +
        "tail -n 12 \"$home/err\" | sed 's/^/note=/'\n" +
        "rm -rf \"$home\"\n" +
        "if [ \"$code\" != 0 ]; then rm -rf \"$new\"; exit 5; fi\n" +
        "site=$(\"$py\" -I -S -c \"import sysconfig; print(sysconfig.get_paths()[\\\"purelib\\\"])\" 2>/dev/null)\n" +
        "if [ -z \"$site\" ] || [ ! -d \"$site\" ]; then rm -rf \"$new\"; echo \"error=site $site\"; exit 6; fi\n" +
        "rm -rf \"$root/.old-$name\" \"$root/.old-$name.pth\"\n" +
        "if [ -d \"$root/$name\" ]; then mv \"$root/$name\" \"$root/.old-$name\" || { rm -rf \"$new\"; exit 10; }; fi\n" +
        "if ! mv \"$new\" \"$root/$name\"; then\n" +
        "  [ -d \"$root/.old-$name\" ] && mv \"$root/.old-$name\" \"$root/$name\"\n" +
        "  rm -rf \"$new\"\n" +
        "  exit 10\n" +
        "fi\n" +
        $"printf '%s,\"check\":%s}}\\n' {SshClient.Quote(manifestHead)} \"$out\" > \"$root/$name/.topst.json\"\n" +
        $"pth=\"$site/{LinkName}\"\n" +
        // the old folder's link comes back with it: its package may not have what the new lines call
        "[ -f \"$pth\" ] && cp \"$pth\" \"$root/.old-$name.pth\"\n" +
        $"printf '%s\\n%s\\n%s\\n' \"$root/$name\" {SshClient.Quote(LinkLine)} {SshClient.Quote(AutoLine)} > \"$pth\"\n" +
        "mkdir -p \"$home\"\n" +
        $"linked=$( (unset {TelemetrySwitch}; cd \"$home\" && HOME=\"$home\" XDG_CACHE_HOME=\"$home/.cache\" OPENBLAS_NUM_THREADS=1 OMP_NUM_THREADS=1 " +
        $"\"$py\" -I -c {SshClient.Quote(LinkCode)}) 2>&1 | tail -n 1)\n" +
        "rm -rf \"$home\"\n" +
        $"if [ \"$linked\" = \"$root/$name/{BoardOrtPackage.Name} 1 auto\" ]; then\n" +
        "  rm -rf \"$root/.old-$name\" \"$root/.old-$name.pth\"\n" +
        "  echo placed\n" +
        "else\n" +
        "  rm -rf \"$root/$name\"\n" +
        "  [ -d \"$root/.old-$name\" ] && mv \"$root/.old-$name\" \"$root/$name\"\n" +
        "  if [ -f \"$root/.old-$name.pth\" ]; then mv \"$root/.old-$name.pth\" \"$pth\"; else rm -f \"$pth\"; fi\n" +
        "  echo \"error=link $linked\"\n" +
        "  exit 6\n" +
        "fi\n" +
        ReadBody;

    /// <summary>Removes the link in the app's Python and the folder; the app's root goes too once it is empty. Ends with <see cref="ReadScript"/>'s lines.</summary>
    public string RemoveScript() =>
        Head() +
        "rm -f \"$pyhome\"/lib/python3*/site-packages/" + LinkName + "\n" +
        "rm -rf \"$root/$name\" \"$root/.new-$name\" \"$root/.old-$name\" \"$root/.old-$name.pth\"\n" +
        "rmdir \"$root\" 2>/dev/null || true\n" +
        "echo removed\n" +
        ReadBody;

    // ---------------------------------------------------------------- on the board

    public async Task<BoardOrtState> ReadAsync(CancellationToken ct = default)
    {
        var result = await RunScriptAsync(ReadScript(), TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        return BoardOrtState.Parse(result.StdOut);
    }

    /// <summary>
    /// Before a model runs with ONNX Runtime (보드 › 실행): writes the app's program for it (<paramref name="program"/>,
    /// the text of <c>ort_serve.py</c>) into the board's /tmp and tells what the board has of ONNX Runtime, in one
    /// connection. Nothing outside /tmp changes and nothing is started.
    /// </summary>
    public async Task<BoardOrtState> PrepareRunAsync(string program, CancellationToken ct = default)
    {
        var result = await RunScriptAsync(BoardOrtRun.PlaceScript(program) + "set +e\n" + ReadScript(), TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        if (!result.Ok)
            throw new BoardException(BoardFailure.Command, "보드의 임시 폴더에 실행 파일을 쓰지 못했어요", result.StdErr.Trim());
        return BoardOrtState.Parse(result.StdOut);
    }

    /// <summary>Space the install needs where the app's folder is: the unpacked folder, twice while the old one is still there.</summary>
    public static long SpaceNeeded(BoardOrtSpec spec, BoardOrtState state) =>
        spec.InstalledBytes + (state.Installed ? state.Bytes : 0) + 8L * 1024 * 1024;

    /// <summary>The manifest's start: what was installed, from which files, when. The board adds what its check said.</summary>
    public string ManifestHead(BoardOrtPackage package, DateTimeOffset now)
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["id"] = "onnxruntime",
            ["version"] = Spec.Version,
            ["provider"] = package.Build,
            ["files"] = Spec.Downloads.ToDictionary(d => d.FileName, d => d.Sha256.ToLowerInvariant()),
            ["installed"] = now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
        }, ManifestJson);
        return json[..^1];
    }

    /// <summary>
    /// Installs the wheels the PC fetched (<see cref="FetchAsync"/>) and the app's provider package on the board, in three
    /// connections. The board is left as it was when it fails: the half-unpacked folder is removed, an installed version stays.
    /// </summary>
    public async Task<BoardOrtState> InstallAsync(BoardOrtPackage package, IReadOnlyList<string> wheels,
        IProgress<BoardUtilityProgress>? progress = null, CancellationToken ct = default)
    {
        var before = await ReadAsync(ct).ConfigureAwait(false);
        if (!before.HasPython)
            throw new BoardUtilityException("unpack", "보드에 앱의 파이썬이 없어요", "보드 › 유틸리티에서 파이썬 3.12를 먼저 설치해 주세요.");
        var need = SpaceNeeded(Spec, before);
        if (before.FreeBytes > 0 && before.FreeBytes < need)
            throw new BoardUtilityException("space", "보드 저장 공간이 부족해요",
                $"약 {BoardAgent.Mb(need)} 필요 · {BoardAgent.Mb(before.FreeBytes)} 남음. 보드에서 파일을 지운 뒤 다시 시도해 주세요.");

        var archive = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(wheels[0]))!, $".ort-upload-{Environment.ProcessId}.tar");
        try
        {
            BoardOrtUpload upload;
            try
            {
                upload = WriteUpload(Spec, package, wheels, archive);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new BoardUtilityException("upload", "보낼 파일을 이 PC에서 준비하지 못했어요", "저장 공간과 작업 폴더를 확인해 주세요.", e.Message, e);
            }

            progress?.Report(new BoardUtilityProgress("upload", 0, upload.Bytes));
            var sent = false;
            var receive = await Ssh.StreamAsync("sh -c " + SshClient.Quote(ReceiveScript(upload)), archive, new Relay<long>(n =>
            {
                progress?.Report(new BoardUtilityProgress("upload", n, upload.Bytes));
                if (n >= upload.Bytes && !sent)
                {
                    sent = true;
                    progress?.Report(new BoardUtilityProgress("unpack"));
                }
            }), TimeSpan.FromMinutes(6), ct).ConfigureAwait(false);
            if (receive.ExitCode != 0)
                throw ReceiveFailure(receive);

            progress?.Report(new BoardUtilityProgress("check"));
            var place = await RunScriptAsync(PlaceScript(ManifestHead(package, DateTimeOffset.Now)), TimeSpan.FromMinutes(3), ct).ConfigureAwait(false);
            if (place.ExitCode != 0 || !Lines(place.StdOut).Contains("placed"))
                throw PlaceFailure(place);
            return BoardOrtState.Parse(place.StdOut);
        }
        catch (Exception e) when (e is BoardUtilityException or BoardException or OperationCanceledException or IOException)
        {
            await CleanUpAsync().ConfigureAwait(false);
            if (e is BoardException board)
                throw new BoardUtilityException("upload", board.Message, "보드가 켜져 있고 연결돼 있는지 확인하고 다시 시도해 주세요.", board.Detail, board);
            throw;
        }
        finally
        {
            try
            {
                File.Delete(archive);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // a file of this process's own name in the downloads folder: the next install writes over it
            }
        }
    }

    /// <summary>Takes ONNX Runtime and the provider off the board: the link in the app's Python and the folder.</summary>
    public async Task<BoardOrtState> RemoveAsync(CancellationToken ct = default)
    {
        var result = await RunScriptAsync(RemoveScript(), TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
        if (result.ExitCode != 0 || !Lines(result.StdOut).Contains("removed"))
            throw new BoardUtilityException("remove", "보드에서 지우지 못했어요", "다시 시도해 주세요.", (result.StdOut + result.StdErr).Trim());
        return BoardOrtState.Parse(result.StdOut);
    }

    /// <summary>What the check on the board said (<c>check=</c> and <c>note=</c> lines of <see cref="PlaceScript"/>), for the log.</summary>
    public static (string? Problem, string Notes) CheckOf(string output)
    {
        string? problem = null;
        var notes = new List<string>();
        foreach (var line in Lines(output))
        {
            if (line.StartsWith("note=", StringComparison.Ordinal))
                notes.Add(line["note=".Length..]);
            else if (line.StartsWith("check=", StringComparison.Ordinal))
            {
                try
                {
                    using var doc = JsonDocument.Parse(line["check=".Length..]);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("problem", out var said)
                        && said.ValueKind == JsonValueKind.String)
                        problem = said.GetString();
                }
                catch (JsonException)
                {
                    // the check ended before it could say anything: its notes are what there is
                }
            }
        }
        return (problem, string.Join("\n", notes));
    }

    private static IEnumerable<string> Lines(string text) => text.Split('\n').Select(l => l.TrimEnd('\r'));

    private static BoardUtilityException ReceiveFailure(SshResult result)
    {
        var detail = (result.StdOut + result.StdErr).Trim();
        return result.ExitCode switch
        {
            4 => new BoardUtilityException("unpack", "보드에 앱의 파이썬이 없어요", "보드 › 유틸리티에서 파이썬 3.12를 먼저 설치해 주세요."),
            3 => new BoardUtilityException("upload", "보드로 보낸 파일이 받은 파일과 달라요",
                "다시 시도해 주세요. 연결이 불안하면 보드와 PC를 같은 공유기에 연결해 주세요.", detail),
            7 => new BoardUtilityException("unpack", "보드에 폴더를 만들지 못했어요", "보드 저장 공간을 확인하고 다시 시도해 주세요.", detail),
            _ => new BoardUtilityException("unpack", "보드에 풀지 못했어요", "보드 저장 공간을 확인하고 다시 시도해 주세요.", detail),
        };
    }

    private static BoardUtilityException PlaceFailure(SshResult result)
    {
        var (problem, notes) = CheckOf(result.StdOut);
        var detail = string.Join("\n", new[] { problem, notes, result.StdErr.Trim() }.Where(t => !string.IsNullOrWhiteSpace(t)));
        switch (result.ExitCode)
        {
            case 5:
                return problem is not null && problem.Contains("found no NPU", StringComparison.Ordinal)
                    ? new BoardUtilityException("check", "이 보드에서 NPU를 찾지 못했어요", "TOPST AI-G 보드인지 확인해 주세요. 보드는 그대로 뒀어요.", detail)
                    : new BoardUtilityException("check", "ONNX Runtime이 NPU 실행 공급자를 불러오지 못했어요",
                        "보드 시스템이 달라서일 수 있어요. 자세한 내용은 로그에 있어요.", detail);
            case 6:
                return new BoardUtilityException("check", "앱의 파이썬에 연결하지 못했어요",
                    $"같은 이름({BoardOrtPackage.Name})의 파이썬 패키지를 라이브러리로 넣었다면 지우고 다시 시도해 주세요.",
                    string.Join("\n", new[] { detail, string.Join("\n", Lines(result.StdOut).Where(l => l.StartsWith("error=", StringComparison.Ordinal))) }
                        .Where(t => t.Length > 0)));
            case 9:
                return new BoardUtilityException("unpack", "보드에 푼 파일을 찾지 못했어요", "다시 시도해 주세요.", detail);
            default:
                return new BoardUtilityException("unpack", "보드에 넣지 못했어요", "다시 시도해 주세요.", (result.StdOut + result.StdErr).Trim());
        }
    }

    private Task<SshResult> RunScriptAsync(string script, TimeSpan timeout, CancellationToken ct) =>
        Ssh.RunAsync("sh -s", Encoding.UTF8.GetBytes(script), timeout, ct);

    /// <summary>After a failed or stopped install: the half-unpacked folder and the check's home go, an installed version stays.</summary>
    private async Task CleanUpAsync()
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await RunScriptAsync(Head() + $"rm -rf \"$root/.new-$name\" {CheckFolder}.*\n", TimeSpan.FromSeconds(20), limit.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is BoardException or OperationCanceledException or IOException)
        {
            // the board went away: the next install starts by removing these
        }
    }

    /// <summary>Hands on every report at once, on the thread that makes it (the caller's own progress decides where it lands).</summary>
    private sealed class Relay<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
