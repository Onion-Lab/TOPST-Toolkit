using System.Formats.Tar;
using System.Globalization;
using System.Net.Http;
using System.Text.RegularExpressions;
using TopstToolkit.Core.Components;

namespace TopstToolkit.Core.Board;

public enum LibraryKind
{
    /// <summary>C/C++ shared libraries from the Ubuntu 22.04 arm64 archive.</summary>
    C,
    /// <summary>A package from PyPI for the app's Python 3.12 on the board.</summary>
    Python,
}

/// <summary>A library found for a word: an Ubuntu package with what it brings along, or a PyPI package.</summary>
public sealed class LibraryCandidate
{
    public required LibraryKind Kind { get; init; }
    public required string Name { get; init; }
    /// <summary>The version people know: 2.0.11 (Ubuntu's 2.0.11-1ubuntu1 without its revision).</summary>
    public required string Version { get; init; }
    public string Summary { get; init; } = "";
    public DebPackage? Package { get; init; }
    public DebClosure? Closure { get; init; }
    /// <summary>The <c>-dev</c> package with the headers, for building programs on the PC (null: the archive has none).</summary>
    public DebPackage? Development { get; init; }
    public PyPackage? Python { get; init; }
    /// <summary>A source folder the app compiles on the PC (④⑤) instead of a package.</summary>
    public SourceFolder? Build { get; init; }
    /// <summary>Whether it would run on the board as far as the index tells; the files are read again before anything is sent.</summary>
    public BoardFit Fit { get; init; } = BoardFit.Unknown;
    public long DownloadBytes { get; init; }
    /// <summary>The board folder's name when it is not the usual one (a build whose name a package of the app has taken).</summary>
    public string? IdOverride { get; init; }

    public bool IsPython => Kind == LibraryKind.Python;
    public bool IsBuild => Build is not null;
    public string Id => IdOverride ?? BoardLibraryInstaller.IdOf(Name, IsPython);
    public string LicenseUrl => Package is { } p ? UbuntuArchive.CopyrightUrl(p) : Python?.ProjectUrl ?? "";
}

/// <summary>A library ready for the board: its manifest, the archive with its files, and what the files ask of the board.</summary>
public sealed record PreparedLibrary(BoardLibraryInfo Info, string Archive, BoardFit Fit, string? Requirement = null)
{
    /// <summary>The package files it was made of (for the PC's development files).</summary>
    public IReadOnlyList<DebFile.Entry> Entries { get; init; } = [];

    /// <summary>Sonames left out because the board has them itself.</summary>
    public IReadOnlyList<string> LeftOut { get; init; } = [];
}

/// <summary>
/// Finding what to put on the board (the user's flow, 2026-11-30: 미리 만든 것 먼저): C/C++ libraries in the Ubuntu
/// 22.04 arm64 archive (the board has the same glibc 2.35), Python packages on PyPI; then fetching them on the PC and
/// reading their files, so that only what runs there is sent.
/// </summary>
public static class BoardLibraryFinder
{
    /// <summary>Packages of the board's own system: never put there by the app (what their versions must be is checked from the files).</summary>
    public static readonly IReadOnlySet<string> BaseSystem = new HashSet<string>(StringComparer.Ordinal)
    {
        "libc6", "libgcc-s1", "libstdc++6", "gcc-12-base", "libc-bin",
    };

    /// <summary>Whether the board has a package already, from the sonames its name promises (checked again from the files).</summary>
    public static bool OnBoardGuess(DebPackage p, BoardLibraryFacts facts)
    {
        if (BaseSystem.Contains(p.Name))
            return true;
        var names = p.GuessedSoNames();
        return names.Count > 0 && names.All(facts.HasOnBoard);
    }

    // ---------------------------------------------------------------- C/C++

    public static IReadOnlyList<LibraryCandidate> FindC(UbuntuArchive archive, string query, BoardLibraryFacts facts, int max = 6) =>
        [.. archive.Search(query, max).Select(p => Candidate(archive, p, facts))];

    public static LibraryCandidate Candidate(UbuntuArchive archive, DebPackage p, BoardLibraryFacts facts)
    {
        var closure = archive.Resolve(p, d => OnBoardGuess(d, facts));
        return new LibraryCandidate
        {
            Kind = LibraryKind.C, Name = p.Name, Version = DebVersion.Upstream(p.Version), Summary = p.Description, Package = p,
            Closure = closure, Development = archive.DevelopmentOf(p), Fit = Estimate(closure, facts), DownloadBytes = closure.DownloadBytes,
        };
    }

    /// <summary>
    /// What the packages ask of the board, from the index: Debian writes the glibc and C++ library a package needs into
    /// its <c>Depends</c> (<c>libc6 (&gt;= 2.34)</c>, <c>libstdc++6 (&gt;= 12)</c>).
    /// </summary>
    public static BoardFit Estimate(DebClosure closure, BoardLibraryFacts facts)
    {
        Version? glibc = null;
        int? gcc = null;
        var usesCxx = false;
        foreach (var p in closure.Install)
            foreach (var entry in p.Depends)
            {
                var r = entry[0];
                if (r.Name == "libc6" && r.Operator == ">=" && LeadingVersion(r.Version) is { } g && (glibc is null || g > glibc))
                    glibc = g;
                else if (r.Name == "libstdc++6")
                {
                    usesCxx = true;
                    if (r.Operator == ">=" && LeadingVersion(r.Version) is { } c && (gcc is null || c.Major > gcc))
                        gcc = c.Major;
                }
            }
        var problems = new List<string>();
        if (glibc is not null && facts.Glibc is { } boardGlibc && glibc > boardGlibc)
            problems.Add($"보드보다 새 glibc({glibc})를 요구해요");
        if (gcc is not null && facts.CxxGcc is { } boardGcc && gcc > boardGcc)
            problems.Add($"보드보다 새 C++ 기본 라이브러리(GLIBCXX {BoardLibraryFacts.GlibcxxOfGcc(gcc.Value)})를 요구해요");
        foreach (var missing in closure.NotFound)
            problems.Add($"같이 넣을 패키지를 찾지 못했어요: {missing}");
        var cxx = gcc is null ? null : BoardLibraryFacts.GlibcxxOfGcc(Math.Min(gcc.Value, facts.CxxGcc ?? gcc.Value));
        return new BoardFit(problems.Count == 0, BoardLibraryInstaller.FitSummary(glibc, usesCxx, cxx), problems);
    }

    /// <summary>The first two numbers of a Debian version (<c>2.34</c>, <c>12</c>, <c>4.1.1</c>); null when it starts otherwise.</summary>
    private static Version? LeadingVersion(string? v)
    {
        if (v is null)
            return null;
        if (v.IndexOf(':') is var colon and > 0)
            v = v[(colon + 1)..];
        var m = Regex.Match(v, @"^(\d+)(?:\.(\d+))?");
        return m.Success
            ? new Version(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0)
            : null;
    }

    /// <summary>A package file, fetched over HTTPS and checked with the SHA-256 of the index (one downloaded before is used again).</summary>
    public static async Task<string> FetchDebAsync(ComponentInstaller installer, DebPackage p, string folder, Action<long>? bytes, CancellationToken ct)
    {
        var relay = bytes is null ? null : new Progress<ComponentProgress>(x =>
        {
            if (x.Done is { } done)
                bytes(done);
        });
        try
        {
            return await installer.FetchAsync("board-library", UbuntuArchive.DownloadOf(p), relay, ct, folder).ConfigureAwait(false);
        }
        catch (ComponentDownloadMismatchException e)
        {
            throw new BoardLibraryException("download", "받은 파일이 공식 파일과 달라요", "받은 파일을 지웠어요. 다시 시도하면 처음부터 받아요.",
                $"{p.FileName}: SHA-256 {e.ActualSha256}", e);
        }
        catch (HttpRequestException e)
        {
            throw new BoardLibraryException("download", $"{p.Name} 패키지를 받지 못했어요", "인터넷 연결을 확인하고 다시 시도해 주세요.", e.Message, e);
        }
        catch (IOException e)
        {
            throw new BoardLibraryException("download", "받은 파일을 이 PC에 저장하지 못했어요", "저장 공간과 작업 폴더를 확인해 주세요.", e.Message, e);
        }
    }

    /// <summary>The files of a package file, read with Windows' own tar.</summary>
    public static async Task<IReadOnlyList<DebFile.Entry>> ReadDebAsync(string deb, CancellationToken ct)
    {
        try
        {
            var data = await DebFile.DataAsync(deb, ct).ConfigureAwait(false);
            return await Task.Run(() => DebFile.Read(data), ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            throw new BoardLibraryException("download", "받은 패키지를 풀지 못했어요", "다시 시도해 주세요. 계속되면 로그를 확인해 주세요.",
                $"{Path.GetFileName(deb)}: {e.Message}", e);
        }
    }

    /// <summary>
    /// Fetches a library and what it brings, reads the files and checks them against the board (the versions of glibc
    /// and of every library they need), then packs what goes there. Nothing is sent yet.
    /// </summary>
    public static async Task<PreparedLibrary> PrepareCAsync(ComponentInstaller installer, BoardLibraryInstaller board, LibraryCandidate c,
        BoardLibraryFacts facts, string folder, IProgress<(string Step, long Done, long Total)>? progress, CancellationToken ct)
    {
        var closure = c.Closure ?? throw new ArgumentException("not a C/C++ library", nameof(c));
        Directory.CreateDirectory(folder);
        var entries = new List<DebFile.Entry>();
        var total = closure.DownloadBytes;
        long done = 0;
        progress?.Report(("download", 0, total));
        foreach (var p in closure.Install)
        {
            var start = done;
            var deb = await FetchDebAsync(installer, p, folder, n => progress?.Report(("download", Math.Min(total, start + n), total)), ct).ConfigureAwait(false);
            done += p.Size;
            progress?.Report(("download", done, total));
            entries.AddRange(await ReadDebAsync(deb, ct).ConfigureAwait(false));
        }

        progress?.Report(("fit", 0, 0));
        var (kept, leftOut) = BoardLibraryInstaller.WithoutBoardLibraries([.. entries.Where(BoardLibraryInstaller.Keeps)], facts);
        var fit = await board.CheckAsync(BoardLibraryInstaller.ElfFiles(kept), facts, Path.Combine(folder, "from-board"), ct).ConfigureAwait(false);
        if (!fit.Fits)
            throw new BoardLibraryException("fit", "보드와 맞지 않아서 넣지 않았어요",
                fit.Problems[0] + (fit.Problems.Count > 1 ? $" 외 {fit.Problems.Count - 1}개" : "") + ". 보드는 그대로예요.", string.Join("\n", fit.Problems));
        var dirs = BoardLibraryInstaller.LibDirsOf(c.Id, kept);
        if (dirs.Count == 0)
            throw new BoardLibraryException("fit", "보드에 넣을 라이브러리 파일이 없어요", "이 패키지에는 .so 파일이 없어요. 다른 패키지를 골라 주세요.");

        var archive = Path.Combine(folder, c.Id + ".tar.gz");
        var bytes = BoardLibraryInstaller.WriteArchive(archive, kept);
        var info = new BoardLibraryInfo
        {
            Id = c.Id, Kind = "c", Title = c.Name, Version = c.Version, Source = "ubuntu-22.04",
            Packages = [.. closure.Install.Select(p => $"{p.Name} {p.Version}")], LibDirs = [.. dirs],
            Installed = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture), Bytes = bytes, License = c.LicenseUrl,
        };
        return new PreparedLibrary(info, archive, fit) { Entries = entries, LeftOut = leftOut };
    }

    // ---------------------------------------------------------------- the PC's development files

    /// <summary>
    /// The headers and libraries of a library for building programs for the board on the PC
    /// (<c>&lt;workspace&gt;\board-sysroot</c>): the library's packages and its <c>-dev</c> package, links written as copies
    /// (Windows cannot make them without rights). Returns the <c>-l</c> names the <c>-dev</c> package's links give.
    /// </summary>
    public static IReadOnlyList<string> WriteSysroot(IEnumerable<DebFile.Entry> entries, string sysroot)
    {
        var list = entries.ToList();
        var byPath = new Dictionary<string, DebFile.Entry>(StringComparer.Ordinal);
        foreach (var e in list)
            byPath.TryAdd(e.Path, e);
        var root = Path.GetFullPath(sysroot);
        var names = new SortedSet<string>(StringComparer.Ordinal);
        var none = new HashSet<string>();
        foreach (var e in list)
        {
            if (!(e.Path.StartsWith("usr/include/", StringComparison.Ordinal) || e.Path.StartsWith("usr/lib/", StringComparison.Ordinal)
                  || e.Path.StartsWith("lib/", StringComparison.Ordinal)) || !BoardLibraryInstaller.SafePath(e.Path, none))
                continue;
            var data = e.Type == TarEntryType.SymbolicLink ? Follow(e, byPath) : e.Data;
            if (data is null)
                continue;
            var target = Path.GetFullPath(Path.Combine(root, e.Path.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, data);
            if (e.Type == TarEntryType.SymbolicLink && Regex.Match(Path.GetFileName(e.Path), @"^lib(.+)\.so$") is { Success: true } m)
                names.Add(m.Groups[1].Value);
        }
        return [.. names];
    }

    /// <summary>The bytes a link of the package points to (through other links of it); null when it leaves the package.</summary>
    private static byte[]? Follow(DebFile.Entry link, Dictionary<string, DebFile.Entry> byPath)
    {
        var current = link;
        for (var hops = 0; hops < 8 && current.Type == TarEntryType.SymbolicLink; hops++)
        {
            var target = current.LinkTarget ?? "";
            var dir = current.Path.Contains('/') ? current.Path[..current.Path.LastIndexOf('/')] : "";
            var path = Normalize(target.StartsWith('/') ? target : dir + "/" + target);
            if (!byPath.TryGetValue(path, out var next))
                return null;
            current = next;
        }
        return current.Type == TarEntryType.SymbolicLink ? null : current.Data;
    }

    private static string Normalize(string path)
    {
        var parts = new List<string>();
        foreach (var p in path.Split('/'))
        {
            if (p is "" or ".")
                continue;
            if (p == "..")
            {
                if (parts.Count > 0)
                    parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(p);
        }
        return string.Join('/', parts);
    }

    // ---------------------------------------------------------------- Python

    /// <summary>
    /// Python packages for a word: the word itself as a PyPI name, and the names Ubuntu's <c>python3-*</c> packages give
    /// (<c>mqtt</c> → <c>python3-paho-mqtt</c> → <c>paho-mqtt</c>). PyPI has no search of its own.
    /// </summary>
    public static async Task<IReadOnlyList<LibraryCandidate>> FindPythonAsync(HttpClient http, UbuntuArchive? archive, string query, CancellationToken ct, int max = 3)
    {
        var word = query.Trim().ToLowerInvariant();
        if (word.Length < 2)
            return [];
        var names = new List<string> { word };
        if (archive is not null)
            names.AddRange(archive.PythonNames(word, max));
        var lookups = names.Distinct(StringComparer.OrdinalIgnoreCase).Take(max + 1).Select(async name =>
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                return await PyPI.LookupAsync(http, name, limit.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or KeyNotFoundException
                                          or InvalidOperationException && !ct.IsCancellationRequested)
            {
                return null;
            }
        });
        var found = await Task.WhenAll(lookups).ConfigureAwait(false);
        return [.. found.OfType<PyPackage>().DistinctBy(p => p.Name.ToLowerInvariant()).Take(max).Select(Candidate)];
    }

    public static LibraryCandidate Candidate(PyPackage p) => new()
    {
        Kind = LibraryKind.Python, Name = p.Name, Version = p.Version, Summary = p.Summary, Python = p, Fit = PythonFit(p), DownloadBytes = p.WheelBytes,
    };

    /// <summary>A wheel for every machine (pure Python) or for aarch64 with a glibc the board has.</summary>
    public static BoardFit PythonFit(PyPackage p)
    {
        if (p.WheelFile is not { } wheel)
            return new BoardFit(false, "", ["보드용(aarch64) 미리 만든 휠이 없어요"]);
        if (wheel.Contains("-none-any", StringComparison.Ordinal))
            return new BoardFit(true, "순수 파이썬 패키지라 그대로 돌아요", []);
        var glibc = Regex.Match(wheel, @"manylinux_2_(\d+)_aarch64") is { Success: true } m ? $"2.{m.Groups[1].Value}"
            : wheel.Contains("manylinux2014_aarch64", StringComparison.Ordinal) ? "2.17" : null;
        return new BoardFit(true, glibc is null ? "aarch64용 휠" : $"aarch64용 휠 · glibc {glibc}까지만 요구", []);
    }

    /// <summary>
    /// Fetches the package and what it needs as wheels for the board (pip of the engine's Python on the PC), and packs
    /// them for the board's pip. Nothing is sent yet.
    /// </summary>
    public static async Task<PreparedLibrary> PreparePythonAsync(string enginePython, LibraryCandidate c, string folder,
        IProgress<(string Step, long Done, long Total)>? progress, CancellationToken ct)
    {
        var p = c.Python ?? throw new ArgumentException("not a Python package", nameof(c));
        Directory.CreateDirectory(folder);
        var requirement = $"{p.Name}=={p.Version}";
        progress?.Report(("download", 0, p.WheelBytes));
        var wheels = await PyPI.DownloadAsync(enginePython, requirement, Path.Combine(folder, c.Id), ct).ConfigureAwait(false);
        if (wheels.Count == 0)
            throw new BoardLibraryException("download", "보드에서 도는 미리 만든 패키지가 없어요", "이 패키지(또는 필요한 패키지)는 보드용(aarch64) 휠이 없어요.");
        var bytes = wheels.Sum(w => new FileInfo(w).Length);
        progress?.Report(("download", bytes, bytes));
        var archive = Path.Combine(folder, c.Id + ".tar.gz");
        PyPI.WriteArchive(archive, wheels);
        var info = new BoardLibraryInfo
        {
            Id = c.Id, Kind = "python", Title = p.Name, Version = p.Version, Source = "pypi",
            Packages = [.. wheels.Select(Path.GetFileName).OfType<string>()],
            Installed = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture), Bytes = bytes, License = p.License,
        };
        return new PreparedLibrary(info, archive, c.Fit, requirement);
    }
}
