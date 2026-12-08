using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TopstToolkit.Core.Components;

namespace TopstToolkit.Core.Board;

/// <summary>A library the app put on the board: <c>/opt/topst-toolkit/libs/&lt;id&gt;/.topst.json</c>.</summary>
public sealed class BoardLibraryInfo
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    /// <summary><c>c</c> (C/C++ shared libraries) or <c>python</c> (a Python package for the app's Python).</summary>
    [JsonPropertyName("kind")] public string Kind { get; init; } = "c";
    [JsonPropertyName("title")] public string Title { get; init; } = "";
    [JsonPropertyName("version")] public string Version { get; init; } = "";
    /// <summary><c>ubuntu-22.04</c>, <c>pypi</c> or <c>build</c>.</summary>
    [JsonPropertyName("source")] public string Source { get; init; } = "";
    [JsonPropertyName("packages")] public List<string> Packages { get; init; } = [];
    [JsonPropertyName("libdirs")] public List<string> LibDirs { get; init; } = [];
    [JsonPropertyName("imports")] public List<string> Imports { get; init; } = [];
    [JsonPropertyName("installed")] public string Installed { get; init; } = "";
    [JsonPropertyName("bytes")] public long Bytes { get; init; }
    [JsonPropertyName("license")] public string License { get; init; } = "";

    /// <summary>What its folder takes on the board now (<c>du</c>), read with the facts.</summary>
    [JsonIgnore] public long BoardBytes { get; set; }

    [JsonIgnore] public bool IsPython => Kind == "python";
}

/// <summary>What an install left: warnings (plugins that need their program, optional Python modules) and the board's state after it.</summary>
public sealed record BoardLibraryResult(IReadOnlyList<string> Warnings, BoardLibraryFacts Facts);

/// <summary>What the board has for libraries: every soname its loader knows, what the app put there, its Python.</summary>
public sealed class BoardLibraryFacts
{
    /// <summary>Soname → path, from <c>ldconfig -p</c>.</summary>
    public IReadOnlyDictionary<string, string> SoNames { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<BoardLibraryInfo> Installed { get; init; } = [];
    /// <summary>The app's Python 3.12 (보드 › 유틸리티) is there.</summary>
    public bool HasPython { get; init; }
    public long FreeBytes { get; init; }
    /// <summary>The board's glibc (2.35 on Telechips Baseline 4.0.17), from the banner of its <c>libc.so.6</c>.</summary>
    public Version? Glibc { get; init; }
    /// <summary>The GCC release of the board's C++ library (11 for <c>libstdc++.so.6.0.29</c>, GLIBCXX 3.4.29).</summary>
    public int? CxxGcc { get; init; }

    public bool Has(string soName) => SoNames.ContainsKey(soName);

    /// <summary>A library of the board itself, not one the app put there (each library brings its own copies).</summary>
    public bool HasOnBoard(string soName) =>
        SoNames.TryGetValue(soName, out var path) && !path.StartsWith(BoardLibraryInstaller.Root + "/", StringComparison.Ordinal);

    /// <summary>The GCC release of a <c>libstdc++.so.6.0.N</c>: GLIBCXX 3.4.N came with it.</summary>
    public static int GccOfLibstdcxx(int n) => n switch
    {
        >= 33 => 14, 31 or 32 => 13, 30 => 12, 29 => 11, 28 => 10, 26 or 27 => 9, 25 => 8, 23 or 24 => 7, _ => 6,
    };

    /// <summary>The GLIBCXX version a GCC release brings: 11 → 3.4.29, 12 → 3.4.30.</summary>
    public static string GlibcxxOfGcc(int gcc) => gcc switch
    {
        >= 14 => "3.4.33", 13 => "3.4.31", >= 10 => $"3.4.{gcc + 18}", 9 => "3.4.26", 8 => "3.4.25", 7 => "3.4.23", _ => "3.4.22",
    };

    public static BoardLibraryFacts Parse(string text)
    {
        var sonames = new Dictionary<string, string>(StringComparer.Ordinal);
        var installed = new List<BoardLibraryInfo>();
        bool python = false;
        long free = 0;
        Version? glibc = null;
        int? gcc = null;
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("ld:", StringComparison.Ordinal))
            {
                // "ld:	libz.so.1 (libc6,AArch64) => /lib/libz.so.1"
                var m = Regex.Match(line, @"^ld:\s*(\S+)\s+\(([^)]*)\)\s+=>\s+(\S+)");
                if (m.Success && (m.Groups[2].Value.Contains("AArch64", StringComparison.Ordinal) || !sonames.ContainsKey(m.Groups[1].Value)))
                    sonames[m.Groups[1].Value] = m.Groups[3].Value;
            }
            else if (line.StartsWith("lib=", StringComparison.Ordinal))
            {
                try
                {
                    if (JsonSerializer.Deserialize<BoardLibraryInfo>(line[4..]) is { Id.Length: > 0 } info)
                        installed.Add(info);
                }
                catch (JsonException)
                {
                    // a manifest half written by an interrupted install: that folder is cleaned by the next install of it
                }
            }
            else if (line == "python=1")
                python = true;
            else if (line.StartsWith("free=", StringComparison.Ordinal))
                free = long.TryParse(line[5..], out var kb) ? kb * 1024 : 0;
            else if (line.StartsWith("glibc=", StringComparison.Ordinal)
                     && Regex.Match(line, @"version (\d+\.\d+)") is { Success: true } g)
                glibc = Version.Parse(g.Groups[1].Value);
            else if (line.StartsWith("cxx=", StringComparison.Ordinal)
                     && Regex.Match(line, @"libstdc\+\+\.so\.6\.0\.(\d+)$") is { Success: true } c)
                gcc = GccOfLibstdcxx(int.Parse(c.Groups[1].Value, CultureInfo.InvariantCulture));
            else if (line.StartsWith("kb=", StringComparison.Ordinal) && line[3..].Split(' ') is [var id, var size]
                     && long.TryParse(size, out var libKb))
                sizes[id] = libKb * 1024;
        }
        foreach (var info in installed)
            info.BoardBytes = sizes.GetValueOrDefault(info.Id);
        return new BoardLibraryFacts { SoNames = sonames, Installed = installed, HasPython = python, FreeBytes = free, Glibc = glibc, CxxGcc = gcc };
    }
}

/// <summary>Whether files would run on the board, and why not: the newest glibc and C++ library versions they ask for.</summary>
public sealed record BoardFit(bool Fits, string Summary, IReadOnlyList<string> Problems)
{
    public static BoardFit Unknown { get; } = new(false, "", []);
}

/// <summary>A Python package on PyPI that would run with the app's Python 3.12 on the board (an aarch64 or pure wheel).</summary>
public sealed record PyPackage(string Name, string Version, string Summary, string License, string? WheelFile, long WheelBytes,
    IReadOnlyList<string> Requires, string ProjectUrl)
{
    public bool HasWheel => WheelFile is not null;
}

/// <summary>Why a library could not be put on the board, in the screen's words.</summary>
public sealed class BoardLibraryException(string stage, string title, string help, string? detail = null, Exception? inner = null)
    : Exception(title, inner)
{
    public string Stage { get; } = stage;
    public string Help { get; } = help;
    public string? Detail { get; } = detail;
}

/// <summary>
/// Libraries on the board (design §11 2026-11-30 "보드에 라이브러리 넣기"): the user's flow is "미리 만든 것 먼저, 없으면
/// 물어보고 컴파일". Each goes into <c>/opt/topst-toolkit/libs/&lt;id&gt;</c> with a manifest; C/C++ libraries are
/// opened by the board's loader before they are kept (<c>topst-runner check-libs</c>), and their folders are put into
/// <c>/etc/ld.so.conf.d/topst-toolkit.conf</c> (then <c>ldconfig</c>) so that every program finds them, as the user
/// asked ("ld library path도 알아서"). Python packages go into a folder of their own that a <c>.pth</c> file adds to
/// the app's Python. Removing one deletes its folder and takes its paths out again. apt and dpkg are never used.
/// </summary>
public sealed class BoardLibraryInstaller(SshClient ssh)
{
    public const string Root = "/opt/topst-toolkit/libs";
    public const string LdConf = "/etc/ld.so.conf.d/topst-toolkit.conf";
    public const string Python = "/opt/topst-toolkit/python/bin/python3.12";
    public const string SitePackages = "/opt/topst-toolkit/python/lib/python3.12/site-packages";
    private const string Upload = "/tmp/topst-upload";

    private readonly Dictionary<string, ElfLibrary?> _boardFiles = new(StringComparer.Ordinal);

    public SshClient Ssh { get; } = ssh;

    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>A folder name for a library: <c>libmosquitto1</c>, <c>py-paho-mqtt</c>.</summary>
    public static string IdOf(string name, bool python) =>
        (python ? "py-" : "") + Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9.+_-]", "-").Trim('-', '.');

    // ---------------------------------------------------------------- reading the board

    /// <summary>
    /// What the board has: every library its loader knows, the manifests of the app's libraries, the app's Python, the
    /// glibc banner (its <c>libc.so.6</c> runs as a program), the C++ library's real file name, the free space.
    /// </summary>
    public static readonly string FactsScript = $$"""
        ldconfig -p 2>/dev/null | sed 's/^/ld:/'
        for m in {{Root}}/*/.topst.json; do
          [ -f "$m" ] || continue
          d=${m%/.topst.json}
          echo "lib=$(tr -d '\n' < "$m")"
          echo "kb=${d##*/} $(du -sk "$d" | cut -f1)"
        done
        [ -x {{Python}} ] && echo python=1
        libc=$(ldconfig -p 2>/dev/null | awk '$1 == "libc.so.6" && /AArch64/ {print $NF; exit}')
        [ -n "$libc" ] && echo "glibc=$("$libc" 2>/dev/null | head -n 1)"
        cxx=$(ldconfig -p 2>/dev/null | awk '$1 == "libstdc++.so.6" && /AArch64/ {print $NF; exit}')
        [ -n "$cxx" ] && echo "cxx=$(readlink -f "$cxx")"
        echo "free=$(df -Pk / | awk 'NR==2 {print $4}')"
        true

        """.ReplaceLineEndings("\n");

    public async Task<BoardLibraryFacts> ReadAsync(CancellationToken ct = default)
    {
        var result = await Ssh.RunAsync("sh -s", Encoding.UTF8.GetBytes(FactsScript), TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        return BoardLibraryFacts.Parse(result.StdOut);
    }

    /// <summary>
    /// Libraries of the board itself (for the symbol versions they define), read once per connection: all of them in
    /// one ssh call (base64 text), since every connection to the board costs seconds; one by one with scp when the
    /// board has no <c>base64</c>.
    /// </summary>
    private async Task ReadBoardFilesAsync(BoardLibraryFacts facts, IEnumerable<string> soNames, string cacheFolder, CancellationToken ct)
    {
        var wanted = soNames.Distinct(StringComparer.Ordinal).Where(s => !_boardFiles.ContainsKey(s) && facts.SoNames.ContainsKey(s)).ToList();
        if (wanted.Count == 0)
            return;
        var script = new StringBuilder("command -v base64 >/dev/null || exit 9\n");
        foreach (var so in wanted)
            script.Append("echo ").Append(SshClient.Quote("@@ " + so)).Append("; base64 ").Append(SshClient.Quote(facts.SoNames[so])).Append('\n');
        var result = await Ssh.RunAsync("sh -s", Encoding.UTF8.GetBytes(script.ToString()), TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
        if (result.ExitCode == 0)
        {
            foreach (var part in result.StdOut.Split("@@ ", StringSplitOptions.RemoveEmptyEntries))
            {
                var newline = part.IndexOf('\n');
                if (newline <= 0)
                    continue;
                try
                {
                    _boardFiles[part[..newline].Trim()] = ElfLibrary.TryParse(Convert.FromBase64String(part[(newline + 1)..].Replace("\n", "").Replace("\r", "")));
                }
                catch (FormatException)
                {
                    // read again below, by scp
                }
            }
        }
        foreach (var so in wanted.Where(s => !_boardFiles.ContainsKey(s)))
        {
            Directory.CreateDirectory(cacheFolder);
            var local = Path.Combine(cacheFolder, so);
            await Ssh.DownloadAsync(facts.SoNames[so], local, ct).ConfigureAwait(false);
            _boardFiles[so] = ElfLibrary.TryParse(await File.ReadAllBytesAsync(local, ct).ConfigureAwait(false));
        }
    }

    // ---------------------------------------------------------------- does it fit

    /// <summary>
    /// Whether these files (all the ELF files of what would go to the board) can be loaded there: every library they
    /// need is among them or on the board, and the board's own libraries define every symbol version they ask for.
    /// </summary>
    /// <param name="appLibraries">Libraries the app put on the board count too (a library built on the PC may use one; a
    /// prebuilt package brings its own copies instead).</param>
    public async Task<BoardFit> CheckAsync(IReadOnlyList<ElfLibrary> files, BoardLibraryFacts facts, string cacheFolder, CancellationToken ct = default,
        bool appLibraries = false)
    {
        var provided = new HashSet<string>(files.Select(f => f.SoName).OfType<string>(), StringComparer.Ordinal);
        // the board's libraries whose versions matter, fetched together
        await ReadBoardFilesAsync(facts, files.SelectMany(f => f.VersionsNeeded.Where(v => v.Value.Count > 0).Select(v => v.Key))
            .Where(so => !provided.Contains(so) && (appLibraries ? facts.Has(so) : facts.HasOnBoard(so))), cacheFolder, ct).ConfigureAwait(false);
        return Fit(files, facts, so => _boardFiles.GetValueOrDefault(so), appLibraries);
    }

    /// <summary>The check behind <see cref="CheckAsync"/>, with the board's own libraries at hand (<paramref name="boardFile"/>).</summary>
    public static BoardFit Fit(IReadOnlyList<ElfLibrary> files, BoardLibraryFacts facts, Func<string, ElfLibrary?> boardFile, bool appLibraries = false)
    {
        var provided = new HashSet<string>(files.Select(f => f.SoName).OfType<string>(), StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var file in files)
        {
            if (!file.IsAArch64)
            {
                problems.Add("AArch64가 아닌 파일이 있어요");
                continue;
            }
            foreach (var needed in file.Needed)
            {
                if (provided.Contains(needed))
                    continue;
                if (!(appLibraries ? facts.Has(needed) : facts.HasOnBoard(needed)))
                {
                    problems.Add($"보드에 없는 라이브러리를 요구해요: {needed}");
                    continue;
                }
                if (!file.VersionsNeeded.TryGetValue(needed, out var versions) || versions.Count == 0)
                    continue;
                if (boardFile(needed) is not { } board)
                    continue;
                foreach (var v in versions.Where(v => !board.VersionsDefined.Contains(v)))
                    problems.Add($"보드의 {needed}보다 새 판을 요구해요: {v}");
            }
        }
        problems = [.. problems.Distinct()];
        var all = files.SelectMany(f => f.VersionsNeeded.Values.SelectMany(v => v)).ToList();
        var glibc = ElfLibrary.Newest(all, "GLIBC_");
        var cxx = ElfLibrary.Newest(all, "GLIBCXX_");
        var usesCxx = files.Any(f => f.Needed.Contains("libstdc++.so.6"));
        return new BoardFit(problems.Count == 0, FitSummary(glibc, usesCxx, cxx?.ToString()), problems);
    }

    /// <summary>"glibc 2.34까지만 요구 · C++ 쓰지 않음": what the screen says a library asks of the board.</summary>
    public static string FitSummary(Version? glibc, bool usesCxx, string? glibcxx) =>
        (glibc is null ? "glibc 판 요구 없음" : $"glibc {glibc}까지만 요구") + " · "
        + (!usesCxx ? "C++ 쓰지 않음" : glibcxx is null ? "C++ 씀" : $"C++ 씀(GLIBCXX {glibcxx}까지)");

    // ---------------------------------------------------------------- C/C++ from the Ubuntu archive

    /// <summary>The ELF files among a package's entries (libraries and programs).</summary>
    public static IReadOnlyList<ElfLibrary> ElfFiles(IEnumerable<DebFile.Entry> entries) =>
        [.. entries.Where(e => e.Data is { Length: > 64 } d && ElfLibrary.LooksLikeElf(d)).Select(e => ElfLibrary.TryParse(e.Data!)).OfType<ElfLibrary>()];

    /// <summary>The sonames a package's files define (<c>DT_SONAME</c> of its libraries).</summary>
    public static IReadOnlyList<string> SoNamesOf(IEnumerable<DebFile.Entry> entries) =>
        [.. ElfFiles(entries).Select(e => e.SoName).OfType<string>().Distinct()];

    /// <summary>What goes to the board from a package: its libraries and links under <c>lib</c>/<c>usr/lib</c>, and its copyright.</summary>
    public static bool Keeps(DebFile.Entry e) =>
        e.Type is TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.SymbolicLink
        && ((e.Path.StartsWith("usr/lib/", StringComparison.Ordinal) || e.Path.StartsWith("lib/", StringComparison.Ordinal))
            || (e.Path.StartsWith("usr/share/doc/", StringComparison.Ordinal) && e.Path.EndsWith("/copyright", StringComparison.Ordinal)));

    /// <summary>
    /// Leaves out the libraries the board has itself (by soname) and the links to them: the app's folders come first in
    /// the loader's path, so a copy there would stand in for the board's own library in every program.
    /// </summary>
    public static (List<DebFile.Entry> Kept, List<string> LeftOut) WithoutBoardLibraries(IReadOnlyList<DebFile.Entry> entries, BoardLibraryFacts facts)
    {
        var dropped = new HashSet<string>(StringComparer.Ordinal);
        var leftOut = new List<string>();
        foreach (var e in entries)
            if (e.Data is { Length: > 64 } d && ElfLibrary.LooksLikeElf(d) && ElfLibrary.TryParse(d) is { SoName: { } so } && facts.HasOnBoard(so))
            {
                dropped.Add(e.Path);
                leftOut.Add(so);
            }
        var kept = new List<DebFile.Entry>();
        foreach (var e in entries)
        {
            if (dropped.Contains(e.Path))
                continue;
            if (e.Type == TarEntryType.SymbolicLink)
            {
                var slash = e.Path.LastIndexOf('/');
                var link = e.LinkTarget ?? "";
                var target = link.StartsWith('/') ? link.TrimStart('/') : (slash > 0 ? e.Path[..(slash + 1)] : "") + link;
                if (facts.HasOnBoard(Path.GetFileName(e.Path)) || dropped.Contains(target))
                    continue;
            }
            kept.Add(e);
        }
        return (kept, [.. leftOut.Distinct()]);
    }

    /// <summary>The folders with shared libraries among the entries, as board paths of the library's folder.</summary>
    public static IReadOnlyList<string> LibDirsOf(string id, IEnumerable<DebFile.Entry> entries) =>
        [.. entries.Where(e => Keeps(e) && Regex.IsMatch(Path.GetFileName(e.Path), @"\.so(\.|$)") && !e.Path.StartsWith("usr/share/", StringComparison.Ordinal))
            .Select(e => $"{Root}/{id}/{e.Path[..e.Path.LastIndexOf('/')]}").Distinct().OrderBy(d => d, StringComparer.Ordinal)];

    /// <summary>
    /// A path that stays inside the library's folder: relative, no <c>..</c>, and not through a link of the package
    /// (a link to <c>/etc</c> followed by a file under it would write outside).
    /// </summary>
    public static bool SafePath(string path, IReadOnlySet<string> links) =>
        path.Length > 0 && !path.StartsWith('/') && !path.Contains('\\') && !path.Contains(':')
        && path.Split('/').All(p => p.Length > 0 && p is not "." and not "..")
        && !Enumerable.Range(1, path.Count(ch => ch == '/')).Any(n => links.Contains(string.Join('/', path.Split('/').Take(n))));

    /// <summary>Writes the entries that go to the board as one gzip tar (links stay links).</summary>
    public static long WriteArchive(string path, IEnumerable<DebFile.Entry> entries)
    {
        long bytes = 0;
        using var file = File.Create(path);
        using var gz = new GZipStream(file, CompressionLevel.Optimal);
        using var writer = new TarWriter(gz, TarEntryFormat.Pax);
        var dirs = new HashSet<string>(StringComparer.Ordinal);
        var links = new HashSet<string>(StringComparer.Ordinal);
        var written = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in entries.Where(Keeps).OrderBy(e => e.Path, StringComparer.Ordinal))
        {
            if (!SafePath(e.Path, links) || dirs.Contains(e.Path) || !written.Add(e.Path))
                continue;
            if (e.Type == TarEntryType.SymbolicLink)
                links.Add(e.Path);
            // the folders first, so that tar on the board makes them with the right mode
            var parts = e.Path.Split('/');
            for (var i = 1; i < parts.Length; i++)
            {
                var dir = string.Join('/', parts[..i]);
                if (dirs.Add(dir))
                    writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, dir) { Mode = (UnixFileMode)0b111_101_101 });
            }
            if (e.Type == TarEntryType.SymbolicLink)
            {
                writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, e.Path) { LinkName = e.LinkTarget ?? "", Mode = (UnixFileMode)0b111_111_111 });
                continue;
            }
            var entry = new PaxTarEntry(TarEntryType.RegularFile, e.Path) { Mode = e.Mode == 0 ? (UnixFileMode)0b110_100_100 : e.Mode };
            entry.DataStream = new MemoryStream(e.Data ?? []);
            writer.WriteEntry(entry);
            bytes += e.Data?.LongLength ?? 0;
        }
        return bytes;
    }

    /// <summary>
    /// Puts C/C++ libraries on the board in two connections (each costs seconds): the archive made by
    /// <see cref="WriteArchive"/> goes through stdin straight into a new folder and the board's loader opens every
    /// library in it; only then it replaces the old folder and its folders go into the loader's path, and the board's
    /// state comes back with it. Returns the warnings of libraries that need a program around them (plugins).
    /// </summary>
    public async Task<BoardLibraryResult> InstallAsync(BoardLibraryInfo info, string archive, IProgress<(string Step, long Done, long Total)>? progress,
        CancellationToken ct = default)
    {
        var id = info.Id;
        var size = new FileInfo(archive).Length;
        try
        {
            progress?.Report(("upload", 0, size));
            var newDirs = info.LibDirs.Select(d => d.Replace($"{Root}/{id}/", $"{Root}/.new-{id}/", StringComparison.Ordinal)).ToList();
            var script = Head(id) +
                "rm -rf \"$root/.new-$id\" && mkdir -p \"$root/.new-$id\" || exit 7\n" +
                "tar -xzf - -C \"$root/.new-$id\" || exit 8\n" +
                $"LD_LIBRARY_PATH={SshClient.Quote(string.Join(':', newDirs))} {BoardAgent.RunnerPath} check-libs {string.Join(' ', newDirs.Select(SshClient.Quote))}\n";
            var check = await Ssh.StreamAsync("sh -c " + SshClient.Quote(script), archive, new Relay<long>(n =>
            {
                progress?.Report(("upload", n, size));
                if (n >= size)
                    progress?.Report(("unpack", 0, 0));
            }), TimeSpan.FromMinutes(3), ct).ConfigureAwait(false);
            if (check.ExitCode is 7 or 8)
                throw new BoardLibraryException("unpack", "보드에 풀지 못했어요", "보드의 저장 공간을 확인하고 다시 시도해 주세요.", check.StdErr.Trim());
            progress?.Report(("check", 0, 0));
            var (hard, soft, done) = CheckResults(check.StdOut);
            if (!done)
                throw new BoardLibraryException("check", "보드에서 라이브러리를 확인하지 못했어요", "다시 시도해 주세요. 계속되면 로그를 확인해 주세요.",
                    (check.StdOut + "\n" + check.StdErr).Trim());
            if (hard.Count > 0)
                throw new BoardLibraryException("check", "보드에서 라이브러리가 열리지 않아요", "보드에 없는 라이브러리나 더 새 판이 필요해요. 자세한 내용은 로그에 있어요.",
                    string.Join("\n", hard));

            progress?.Report(("register", 0, 0));
            var output = await RunAsync(Head(id) +
                "set -e\n" +
                "rm -rf \"$root/.old-$id\"\n" +
                "if [ -d \"$root/$id\" ]; then mv \"$root/$id\" \"$root/.old-$id\"; fi\n" +
                "mv \"$root/.new-$id\" \"$root/$id\"\n" +
                "rm -rf \"$root/.old-$id\"\n" +
                $"printf '%s\\n' {SshClient.Quote(JsonSerializer.Serialize(info, ManifestJson))} > \"$root/$id/.topst.json\"\n" +
                $"printf '%s\\n' {string.Join(' ', info.LibDirs.Select(SshClient.Quote))} > \"$root/$id/.topst-libdirs\"\n" +
                LdConfScript +
                "set +e\n" +
                FactsScript, "register", "라이브러리 경로를 등록하지 못했어요", ct).ConfigureAwait(false);
            return new BoardLibraryResult(soft, BoardLibraryFacts.Parse(output));
        }
        catch (Exception e) when (e is BoardLibraryException or BoardException or OperationCanceledException or IOException)
        {
            await CleanUpAsync(id).ConfigureAwait(false);
            if (e is BoardException board)
                throw new BoardLibraryException("upload", board.Message, "보드가 켜져 있고 연결돼 있는지 확인하고 다시 시도해 주세요.", board.Detail, board);
            throw;
        }
    }

    /// <summary>
    /// Errors of <c>topst-runner check-libs</c>: missing libraries or versions (it would not load) and the rest
    /// (plugins that need their program, warnings); <c>Done</c> when the runner got to the end.
    /// </summary>
    public static (List<string> Hard, List<string> Soft, bool Done) CheckResults(string output)
    {
        var hard = new List<string>();
        var soft = new List<string>();
        var done = false;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.TrimStart().StartsWith('{'))
                continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("done", out _))
                {
                    done = true;
                    continue;
                }
                if (!doc.RootElement.TryGetProperty("error", out var error))
                    continue;
                var text = error.GetString() ?? "";
                var lib = doc.RootElement.TryGetProperty("lib", out var l) ? Path.GetFileName(l.GetString() ?? "") + ": " : "";
                (text.Contains("not found", StringComparison.Ordinal) || text.Contains("cannot open shared object", StringComparison.Ordinal)
                    || text.Contains("No such file", StringComparison.Ordinal) ? hard : soft).Add(lib + text);
            }
            catch (JsonException)
            {
            }
        }
        return (hard, soft, done);
    }

    /// <summary>
    /// Writes the app's loader path file from the folders of every library the app put there (none: no file), then
    /// <c>ldconfig</c>. The board's <c>/etc/ld.so.conf</c> includes <c>/etc/ld.so.conf.d/*.conf</c>.
    /// </summary>
    public const string LdConfScript =
        "conf=" + LdConf + "\n" +
        "dirs=$(cat " + Root + "/*/.topst-libdirs 2>/dev/null || true)\n" +
        "if [ -n \"$dirs\" ]; then\n" +
        "  mkdir -p /etc/ld.so.conf.d\n" +
        "  { echo '# TOPST Toolkit: the libraries it put on this board; removed with them'; echo \"$dirs\"; } > \"$conf.tmp\"\n" +
        "  mv \"$conf.tmp\" \"$conf\"\n" +
        "elif [ -f \"$conf\" ]; then\n" +
        "  rm -f \"$conf\"\n" +
        "  rmdir /etc/ld.so.conf.d 2>/dev/null || true\n" +
        "fi\n" +
        "ldconfig\n";

    // ---------------------------------------------------------------- Python packages

    /// <summary>
    /// Puts Python wheels (the package and what it needs, fetched on the PC for the board) into a folder of their own and
    /// adds it to the app's Python with a <c>.pth</c> file, in two connections: the wheels go through stdin to the
    /// board's pip and every top-level module is imported; only then the folder is kept and linked.
    /// </summary>
    public async Task<BoardLibraryResult> InstallPythonAsync(BoardLibraryInfo info, string requirement, string wheelsArchive,
        IProgress<(string Step, long Done, long Total)>? progress, CancellationToken ct = default)
    {
        var id = info.Id;
        var size = new FileInfo(wheelsArchive).Length;
        try
        {
            progress?.Report(("upload", 0, size));
            var script = Head(id) +
                $"[ -x {Python} ] || {{ echo 'the app Python is not on the board' >&2; exit 4; }}\n" +
                $"w={Upload}/$id\n" +
                "rm -rf \"$root/.new-$id\" \"$w\" && mkdir -p \"$root\" \"$w\" || exit 7\n" +
                "tar -xzf - -C \"$w\" || exit 8\n" +
                $"{Python} -m pip install --no-index --find-links \"$w\" --target \"$root/.new-$id\" --no-warn-script-location --disable-pip-version-check --quiet {SshClient.Quote(requirement)} || {{ rm -rf \"$w\"; exit 5; }}\n" +
                "rm -rf \"$w\"\n" +
                $"rmdir {Upload} 2>/dev/null\n" +
                $"{Python} -c {SshClient.Quote(ImportCheck)} \"$root/.new-$id\"\n";
            var run = await Ssh.StreamAsync("sh -c " + SshClient.Quote(script), wheelsArchive, new Relay<long>(n =>
            {
                progress?.Report(("upload", n, size));
                if (n >= size)
                    progress?.Report(("unpack", 0, 0));
            }), TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
            switch (run.ExitCode)
            {
                case 4:
                    throw new BoardLibraryException("unpack", "보드에 앱의 파이썬이 없어요", "보드 › 유틸리티에서 파이썬을 먼저 설치해 주세요.");
                case 7 or 8:
                    throw new BoardLibraryException("unpack", "보드에 풀지 못했어요", "보드의 저장 공간을 확인하고 다시 시도해 주세요.", run.StdErr.Trim());
                case 5:
                    throw new BoardLibraryException("unpack", "보드의 파이썬에 패키지를 넣지 못했어요", "자세한 내용은 로그에 있어요.", run.StdErr.Trim());
            }

            progress?.Report(("check", 0, 0));
            List<string> imports, failed;
            try
            {
                using var doc = JsonDocument.Parse(run.StdOut.Trim().Split('\n').Last());
                imports = [.. doc.RootElement.GetProperty("ok").EnumerateArray().Select(e => e.GetString() ?? "")];
                failed = [.. doc.RootElement.GetProperty("failed").EnumerateArray().Select(e => e.GetString() ?? "")];
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException)
            {
                throw new BoardLibraryException("check", "보드에서 파이썬 패키지를 확인하지 못했어요", "다시 시도해 주세요.", (run.StdOut + run.StdErr).Trim());
            }
            // a module that needs a library or glibc the board lacks is a package that does not run there; one that
            // needs an optional Python package (a test folder that imports pytest) is only noted
            var broken = failed.Where(IsNativeFailure).ToList();
            if (broken.Count > 0 || (imports.Count == 0 && failed.Count > 0))
                throw new BoardLibraryException("check", "보드에서 파이썬 패키지를 불러오지 못했어요", "보드에 없는 라이브러리가 필요할 수 있어요. 자세한 내용은 로그에 있어요.",
                    string.Join("\n", broken.Count > 0 ? broken : failed));

            progress?.Report(("register", 0, 0));
            var kept = new BoardLibraryInfo
            {
                Id = info.Id, Kind = info.Kind, Title = info.Title, Version = info.Version, Source = info.Source, Packages = info.Packages,
                Imports = imports, Installed = info.Installed, Bytes = info.Bytes, License = info.License,
            };
            var output = await RunAsync(Head(id) +
                "set -e\n" +
                "rm -rf \"$root/.old-$id\"\n" +
                "if [ -d \"$root/$id\" ]; then mv \"$root/$id\" \"$root/.old-$id\"; fi\n" +
                "mv \"$root/.new-$id\" \"$root/$id\"\n" +
                "rm -rf \"$root/.old-$id\"\n" +
                $"printf '%s\\n' {SshClient.Quote(JsonSerializer.Serialize(kept, ManifestJson))} > \"$root/$id/.topst.json\"\n" +
                $"printf '%s\\n' \"$root/$id\" > {SitePackages}/topst-lib-$id.pth\n" +
                "set +e\n" +
                FactsScript, "register", "앱의 파이썬에 등록하지 못했어요", ct).ConfigureAwait(false);
            return new BoardLibraryResult(failed, BoardLibraryFacts.Parse(output));
        }
        catch (Exception e) when (e is BoardLibraryException or BoardException or OperationCanceledException or IOException)
        {
            await CleanUpAsync(id).ConfigureAwait(false);
            if (e is BoardException board)
                throw new BoardLibraryException("upload", board.Message, "보드가 켜져 있고 연결돼 있는지 확인하고 다시 시도해 주세요.", board.Detail, board);
            throw;
        }
    }

    /// <summary>An import error that comes from the board's libraries (a missing library or glibc version, a wrong file), not from Python.</summary>
    public static bool IsNativeFailure(string message) =>
        new[] { "cannot open shared object", "undefined symbol", "version `GLIBC", "wrong ELF class", "invalid ELF header", "Exec format error" }
            .Any(m => message.Contains(m, StringComparison.Ordinal));

    /// <summary>Imports every top-level module of the packages in a folder (from their RECORD files); one JSON line.</summary>
    public const string ImportCheck =
        "import glob, importlib, json, os, sys\n" +
        "target = sys.argv[1]\n" +
        "sys.path.insert(0, target)\n" +
        "names = set()\n" +
        "for record in glob.glob(os.path.join(target, '*.dist-info', 'RECORD')):\n" +
        "    for line in open(record, encoding='utf-8'):\n" +
        "        top = line.split(',')[0].split('/')[0]\n" +
        "        if top.endswith(('.dist-info', '.data', '.pth')) or top in ('bin', '__pycache__', '..', ''):\n" +
        "            continue\n" +
        "        top = top[:-3] if top.endswith('.py') else top.split('.')[0]\n" +
        "        if top.isidentifier():\n" +
        "            names.add(top)\n" +
        "ok, failed = [], []\n" +
        "for name in sorted(names):\n" +
        "    try:\n" +
        "        importlib.import_module(name)\n" +
        "        ok.append(name)\n" +
        "    except Exception as e:\n" +
        "        failed.append('%s: %s' % (name, e))\n" +
        "print(json.dumps({'ok': ok, 'failed': failed}))\n";

    // ---------------------------------------------------------------- removing

    /// <summary>
    /// Takes a library off the board: its folder, its loader path or its <c>.pth</c>; empty folders of the app go too.
    /// Returns the board's state after it.
    /// </summary>
    public async Task<BoardLibraryFacts> RemoveAsync(string id, CancellationToken ct = default) =>
        BoardLibraryFacts.Parse(await RunAsync(Head(id) +
            "set -e\n" +
            $"rm -f {SitePackages}/topst-lib-$id.pth\n" +
            "rm -rf \"$root/$id\" \"$root/.new-$id\" \"$root/.old-$id\"\n" +
            LdConfScript +
            "rmdir \"$root\" 2>/dev/null || true\n" +
            "set +e\n" +
            FactsScript, "remove", "보드에서 지우지 못했어요", ct).ConfigureAwait(false));

    private async Task CleanUpAsync(string id)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await Ssh.RunAsync("sh -s", Encoding.UTF8.GetBytes(Head(id) +
                $"rm -rf \"$root/.new-$id\" {Upload}/$id {Upload}/$id.tar.gz\n" +
                $"rmdir {Upload} 2>/dev/null || true\n" +
                "rmdir \"$root\" 2>/dev/null || true\n"), TimeSpan.FromSeconds(20), limit.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is BoardException or OperationCanceledException or IOException)
        {
            // the board went away: the next install of this library starts by removing these
        }
    }

    private static string Head(string id)
    {
        if (!Regex.IsMatch(id, "^[a-z0-9][a-z0-9.+_-]*$"))
            throw new ArgumentException("not a library folder name: " + id, nameof(id));
        return $"root={SshClient.Quote(Root)}\nid={SshClient.Quote(id)}\n";
    }

    private async Task<string> RunAsync(string script, string stage, string title, CancellationToken ct)
    {
        var result = await Ssh.RunAsync("sh -s", Encoding.UTF8.GetBytes(script), TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
        if (!result.Ok)
            throw new BoardLibraryException(stage, title, "다시 시도해 주세요. 계속되면 로그를 확인해 주세요.", (result.StdOut + "\n" + result.StdErr).Trim());
        return result.StdOut;
    }

    private sealed class Relay<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}

/// <summary>Python packages from PyPI for the app's Python 3.12 on the board (aarch64, glibc 2.35).</summary>
public static class PyPI
{
    /// <summary>The platforms of the board for pip: manylinux up to glibc 2.35, aarch64.</summary>
    public static IReadOnlyList<string> Platforms { get; } =
        [.. Enumerable.Range(17, 35 - 17 + 1).Reverse().Select(m => $"manylinux_2_{m}_aarch64"), "manylinux2014_aarch64"];

    /// <summary>A wheel file name that runs on the board with Python 3.12: pure (<c>py3-none-any</c>), or cp312/abi3 for manylinux aarch64 ≤ 2.35.</summary>
    public static bool Fits(string wheel)
    {
        var parts = Path.GetFileNameWithoutExtension(wheel).Split('-');
        if (parts.Length < 5)
            return false;
        var (py, abi, platform) = (parts[^3], parts[^2], parts[^1]);
        var pythonOk = py.Split('.').Any(t => t is "py3" or "cp312" || (abi == "abi3" && Regex.IsMatch(t, "^cp3([2-9]|1[0-2])$")));
        var abiOk = abi.Split('.').Any(a => a is "none" or "abi3" or "cp312");
        var platformOk = platform.Split('.').Any(p => p == "any" || p == "manylinux2014_aarch64"
                                                      || (Regex.Match(p, @"^manylinux_2_(\d+)_aarch64$") is { Success: true } m && int.Parse(m.Groups[1].Value) <= 35));
        return pythonOk && abiOk && platformOk;
    }

    /// <summary>A package by its name (PyPI has no search): its newest version and the wheel that would run on the board.</summary>
    public static async Task<PyPackage?> LookupAsync(HttpClient http, string name, CancellationToken ct = default)
    {
        using var response = await http.GetAsync($"https://pypi.org/pypi/{Uri.EscapeDataString(name.Trim())}/json", ct).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var info = doc.RootElement.GetProperty("info");
        string Text(string field) => info.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        string? wheel = null;
        long bytes = 0;
        if (doc.RootElement.TryGetProperty("urls", out var urls))
            foreach (var f in urls.EnumerateArray())
            {
                var file = f.GetProperty("filename").GetString() ?? "";
                if (file.EndsWith(".whl", StringComparison.OrdinalIgnoreCase) && Fits(file))
                {
                    wheel = file;
                    bytes = f.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
                    if (file.Contains("-none-any", StringComparison.Ordinal))
                        break;
                }
            }
        var requires = info.TryGetProperty("requires_dist", out var rd) && rd.ValueKind == JsonValueKind.Array
            ? rd.EnumerateArray().Select(r => r.GetString() ?? "").Where(r => !r.Contains("extra ==", StringComparison.Ordinal))
                .Select(r => Regex.Match(r, "^[A-Za-z0-9._-]+").Value).Where(r => r.Length > 0).Distinct().ToList()
            : [];
        var license = Text("license_expression");
        if (license.Length == 0)
            license = Text("license");
        if (license.Length > 40)
            license = "";
        return new PyPackage(Text("name"), Text("version"), Text("summary"), license, wheel, bytes, requires,
            $"https://pypi.org/project/{Text("name")}/{Text("version")}/");
    }

    /// <summary>
    /// The wheels of a package and what it needs, for the board (pip of the engine on the PC: <c>pip download
    /// --only-binary=:all: --platform … --python-version 3.12</c>). No wheel for the board: <see cref="BoardLibraryException"/>.
    /// </summary>
    public static async Task<IReadOnlyList<string>> DownloadAsync(string pythonExe, string requirement, string folder, CancellationToken ct = default)
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(folder);
        var psi = new ProcessStartInfo(pythonExe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-I", "-m", "pip", "download", requirement, "--dest", folder, "--only-binary=:all:", "--python-version", "3.12",
                     "--implementation", "cp", "--abi", "cp312", "--abi", "abi3", "--abi", "none", "--disable-pip-version-check", "--no-input", "--no-cache-dir",
                     "--progress-bar", "off", "--index-url", "https://pypi.org/simple" })
            psi.ArgumentList.Add(a);
        foreach (var p in Platforms)
        {
            psi.ArgumentList.Add("--platform");
            psi.ArgumentList.Add(p);
        }
        foreach (var key in psi.Environment.Keys.Where(k => k.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase)).ToList())
            psi.Environment.Remove(key);
        using var process = Process.Start(psi) ?? throw new IOException("could not start the engine's Python");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        var text = (await stdout.ConfigureAwait(false)) + (await stderr.ConfigureAwait(false));
        if (process.ExitCode != 0)
        {
            if (text.Contains("No matching distribution", StringComparison.OrdinalIgnoreCase) || text.Contains("Could not find a version", StringComparison.OrdinalIgnoreCase))
                throw new BoardLibraryException("download", "보드에서 도는 미리 만든 패키지가 없어요", "이 패키지(또는 필요한 패키지)는 보드용(aarch64) 휠이 없어요.", text.Trim());
            throw new BoardLibraryException("download", "파이썬 패키지를 받지 못했어요", "인터넷 연결을 확인하고 다시 시도해 주세요.", text.Trim());
        }
        return [.. Directory.EnumerateFiles(folder, "*.whl").OrderBy(f => f, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The wheels as one gzip tar for the board.</summary>
    public static void WriteArchive(string path, IEnumerable<string> wheels)
    {
        using var file = File.Create(path);
        using var gz = new GZipStream(file, CompressionLevel.Fastest);
        using var writer = new TarWriter(gz, TarEntryFormat.Pax);
        foreach (var wheel in wheels)
            writer.WriteEntry(wheel, Path.GetFileName(wheel));
    }
}
