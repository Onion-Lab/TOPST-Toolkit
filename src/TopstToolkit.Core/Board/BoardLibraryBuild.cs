using System.Formats.Tar;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TopstToolkit.Engine;
using TopstToolkit.Engine.Commands;
using TopstToolkit.Engine.Parsing;
using TopstToolkit.Engine.Runner;

namespace TopstToolkit.Core.Board;

/// <summary>What a source folder holds, as far as the app can build it (design §5.10 ④).</summary>
public enum SourceKind
{
    /// <summary>A CMake project (<c>CMakeLists.txt</c> at its top): the app builds it.</summary>
    CMake,
    /// <summary>Autotools (<c>configure</c>, <c>configure.ac</c>): needs a Linux shell, which Windows has not.</summary>
    Configure,
    /// <summary>Meson (<c>meson.build</c>).</summary>
    Meson,
    /// <summary>Only a <c>Makefile</c>.</summary>
    Make,
    /// <summary>None of those, or no folder.</summary>
    Unknown,
}

/// <summary>A source folder the user picked: what it is, its project name and version, how many C and C++ files it has.</summary>
public sealed record SourceFolder(string Path, SourceKind Kind, string Name, string Version, int CFiles, int CxxFiles)
{
    public bool CanBuild => Kind == SourceKind.CMake;
    public int Files => CFiles + CxxFiles;
    public bool UsesCxx => CxxFiles > 0;

    /// <summary>The chip next to the folder: "CMake 프로젝트", "./configure 소스" ...</summary>
    public string KindText => Kind switch
    {
        SourceKind.CMake => "CMake 프로젝트",
        SourceKind.Configure => "./configure 소스",
        SourceKind.Meson => "Meson 프로젝트",
        SourceKind.Make => "Makefile만 있음",
        _ => "CMakeLists.txt 없음",
    };

    /// <summary>Why the app cannot build it, in the screen's words ("" when it can).</summary>
    public string Problem => Kind switch
    {
        SourceKind.CMake => "",
        SourceKind.Configure => "./configure로 빌드하는 소스예요. 리눅스 셸이 있어야 해서 앱에서는 빌드할 수 없어요.",
        SourceKind.Meson => "Meson으로 빌드하는 소스예요. 앱은 CMake 프로젝트만 빌드해요.",
        SourceKind.Make => "Makefile만 있는 소스예요. 앱은 CMake 프로젝트만 빌드해요.",
        _ => "이 폴더 맨 위에 CMakeLists.txt가 없어요. 소스의 맨 위 폴더를 골라 주세요.",
    };

    /// <summary>"CMakeLists.txt · C++ 파일 42개" (mockup ⑤ 소스 확인).</summary>
    public string Summary => "CMakeLists.txt · " + (CxxFiles > 0 && CFiles > 0 ? $"C/C++ 파일 {Files}개" : CxxFiles > 0 ? $"C++ 파일 {CxxFiles}개" : $"C 파일 {CFiles}개");

    private static readonly string[] CExtensions = [".c"];
    private static readonly string[] CxxExtensions = [".cc", ".cpp", ".cxx", ".c++", ".cp"];
    private static readonly string[] SkippedFolders = [".git", ".svn", ".hg", "CMakeFiles", "node_modules", ".vs", ".vscode", ".idea"];

    /// <summary>Looks at a folder (the top of a source tree): its build system, project name and version, and its source files.</summary>
    public static SourceFolder Inspect(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        var folderName = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(full));
        if (!Directory.Exists(full))
            return new SourceFolder(full, SourceKind.Unknown, folderName, "", 0, 0);
        bool Has(string name) => File.Exists(System.IO.Path.Combine(full, name));
        var kind = Has("CMakeLists.txt") ? SourceKind.CMake
            : Has("configure") || Has("configure.ac") || Has("configure.in") || Has("autogen.sh") || Has("Makefile.am") ? SourceKind.Configure
            : Has("meson.build") ? SourceKind.Meson
            : Has("Makefile") || Has("makefile") || Has("GNUmakefile") ? SourceKind.Make
            : SourceKind.Unknown;
        var (name, version) = kind == SourceKind.CMake ? Project(File.ReadAllText(System.IO.Path.Combine(full, "CMakeLists.txt"))) : (null, null);
        var (c, cxx) = CountSources(full);
        return new SourceFolder(full, kind, name ?? folderName, version ?? "", c, cxx);
    }

    /// <summary>The name and version of the top <c>project()</c> call; null for what is a variable or missing.</summary>
    public static (string? Name, string? Version) Project(string cmakeLists)
    {
        var text = Regex.Replace(cmakeLists, @"#[^\n]*", "");
        var call = Regex.Match(text, @"\bproject\s*\(([^)]*)\)", RegexOptions.IgnoreCase);
        if (!call.Success)
            return (null, null);
        var args = Regex.Matches(call.Groups[1].Value, "\"[^\"]*\"|[^\\s\"]+").Select(m => m.Value.Trim('"')).ToList();
        var name = args.Count > 0 && Regex.IsMatch(args[0], @"^[A-Za-z0-9_.+-]+$") ? args[0] : null;
        var at = args.FindIndex(a => a.Equals("VERSION", StringComparison.OrdinalIgnoreCase));
        var version = at >= 0 && at + 1 < args.Count && Regex.IsMatch(args[at + 1], @"^\d+(\.\d+)*$") ? args[at + 1] : null;
        return (name, version);
    }

    private static (int C, int Cxx) CountSources(string root)
    {
        int c = 0, cxx = 0, seen = 0;
        var stack = new Stack<string>([root]);
        while (stack.Count > 0 && seen < 50_000)
        {
            var dir = stack.Pop();
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = System.IO.Path.GetFileName(sub);
                    // build folders of an earlier build are not sources
                    if (!SkippedFolders.Contains(name, StringComparer.OrdinalIgnoreCase) && !File.Exists(System.IO.Path.Combine(sub, "CMakeCache.txt")))
                        stack.Push(sub);
                }
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    seen++;
                    var ext = System.IO.Path.GetExtension(file).ToLowerInvariant();
                    if (CExtensions.Contains(ext))
                        c++;
                    else if (CxxExtensions.Contains(ext))
                        cxx++;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // a folder the user cannot read is left out of the count
            }
        }
        return (c, cxx);
    }
}

/// <summary>
/// The compile tools of the <c>board-build</c> component (<c>components\build</c>): the Arm GNU-A 9.2 toolchain with its
/// C++ part in <c>gcc</c>, CMake in <c>cmake</c>, Ninja in <c>ninja</c>.
/// </summary>
public sealed record BuildTools(string Folder)
{
    public const string Triple = "aarch64-none-linux-gnu";

    /// <summary>The toolchain's top folder.</summary>
    public string Gcc => Path.Combine(Folder, "gcc");
    public string CCompiler => Path.Combine(Gcc, "bin", Triple + "-gcc.exe");
    public string CxxCompiler => Path.Combine(Gcc, "bin", Triple + "-g++.exe");
    public string Sysroot => Path.Combine(Gcc, Triple, "libc");
    /// <summary>The C++ headers (<c>include/c++/9.2.1</c>).</summary>
    public string CxxHeaders => Path.Combine(Gcc, Triple, "include", "c++", "9.2.1");
    /// <summary>The toolchain's own libraries (libstdc++, libgcc_s).</summary>
    public string Libraries => Path.Combine(Gcc, Triple, "lib64");
    public string Tool(string name) => Path.Combine(Gcc, Triple, "bin", name + ".exe");
    public string Cmake => Path.Combine(Folder, "cmake", "bin", "cmake.exe");
    public string Ninja => Path.Combine(Folder, "ninja", "ninja.exe");

    public bool IsComplete => File.Exists(CCompiler) && File.Exists(CxxCompiler) && File.Exists(Cmake) && File.Exists(Ninja);
}

/// <summary>What <see cref="BoardLibraryBuild.BuildAsync"/> made: the installed tree on the PC and the shared libraries in it.</summary>
public sealed record LibraryBuildOutput(string Stage, IReadOnlyList<string> Libraries, string Log, TimeSpan Elapsed);

/// <summary>
/// Compiling a CMake project for the board on the PC (design §5.10 ④⑤, the user's flow of 2026-11-30): a toolchain file
/// made by the app, CMake with Ninja, the Arm GNU-A 9.2 cross compiler (its glibc 2.30 and libstdc++ 6.0.28 are older
/// than the board's 2.35 and 6.0.29, so what it builds runs there), then the libraries packed for the board the same
/// way as a prebuilt package's.
/// </summary>
public static class BoardLibraryBuild
{
    public const string ToolchainFileName = "topst-aarch64.cmake";

    /// <summary>
    /// The CMake toolchain file. Paths in forward slashes. The C++ headers are named directly (<c>-nostdinc++</c> and
    /// <c>-isystem</c>): the path gcc makes for them itself (<c>bin/../lib/gcc/…/../../../../</c>) is long, and the
    /// compiler's Windows build cannot open a file under a path longer than 260 characters. The toolchain's library folder
    /// is named on the link line, which a path with spaces needs (NetSoBuild.LibraryFlags). <paramref name="boardSysroot"/>
    /// is the PC's copy of the board's headers and libraries (development files fetched with prebuilt libraries).
    /// </summary>
    public static string ToolchainFile(BuildTools tools, string? boardSysroot)
    {
        static string P(string path) => Path.GetFullPath(path).Replace('\\', '/');
        static string Q(string path) => "\\\"" + P(path) + "\\\"";
        var b = new StringBuilder();
        b.Append("# Made by TOPST Toolkit: builds for the TOPST AI-G board (aarch64 Linux, glibc 2.35) with the Arm GNU-A 9.2 toolchain.\n");
        b.Append("set(CMAKE_SYSTEM_NAME Linux)\n");
        b.Append("set(CMAKE_SYSTEM_PROCESSOR aarch64)\n");
        b.Append("set(CMAKE_LIBRARY_ARCHITECTURE aarch64-linux-gnu)\n");
        b.Append($"set(CMAKE_C_COMPILER \"{P(tools.CCompiler)}\")\n");
        b.Append($"set(CMAKE_CXX_COMPILER \"{P(tools.CxxCompiler)}\")\n");
        foreach (var (variable, tool) in new[] { ("CMAKE_AR", "ar"), ("CMAKE_RANLIB", "ranlib"), ("CMAKE_STRIP", "strip") })
            b.Append($"set({variable} \"{P(tools.Tool(tool))}\" CACHE FILEPATH \"\" FORCE)\n");
        b.Append($"set(CMAKE_SYSROOT \"{P(tools.Sysroot)}\")\n");
        var cxx = tools.CxxHeaders;
        b.Append($"set(CMAKE_CXX_FLAGS_INIT \"-nostdinc++ -isystem {Q(cxx)} -isystem {Q(Path.Combine(cxx, BuildTools.Triple))} -isystem {Q(Path.Combine(cxx, "backward"))}\")\n");
        var link = $"-L{Q(tools.Libraries)}";
        if (boardSysroot is not null)
            foreach (var dir in BoardLibDirs(boardSysroot))
                link += $" -Wl,-rpath-link,{Q(dir)}";
        // programs of the project (tests, examples) may link libraries whose own needs are only on the board
        b.Append($"set(CMAKE_EXE_LINKER_FLAGS_INIT \"{link} -Wl,--allow-shlib-undefined\")\n");
        b.Append($"set(CMAKE_SHARED_LINKER_FLAGS_INIT \"{link}\")\n");
        b.Append($"set(CMAKE_MODULE_LINKER_FLAGS_INIT \"{link}\")\n");
        if (boardSysroot is not null)
            b.Append($"set(CMAKE_FIND_ROOT_PATH \"{P(boardSysroot)}\")\n");
        b.Append("set(CMAKE_FIND_ROOT_PATH_MODE_PROGRAM NEVER)\n");
        b.Append("set(CMAKE_FIND_ROOT_PATH_MODE_LIBRARY ONLY)\n");
        b.Append("set(CMAKE_FIND_ROOT_PATH_MODE_INCLUDE ONLY)\n");
        b.Append("set(CMAKE_FIND_ROOT_PATH_MODE_PACKAGE ONLY)\n");
        return b.ToString();
    }

    /// <summary>The library folders of the PC's copy of the board (Ubuntu's multiarch folder, and <c>usr/lib</c> for what the app built).</summary>
    public static IEnumerable<string> BoardLibDirs(string boardSysroot) =>
        [Path.Combine(boardSysroot, "usr", "lib", "aarch64-linux-gnu"), Path.Combine(boardSysroot, "usr", "lib")];

    /// <summary>The CMake command line that sets the project up for the board in <paramref name="buildDir"/>.</summary>
    public static IReadOnlyList<string> ConfigureArguments(BuildTools tools, string source, string buildDir, string toolchainFile, string stage)
    {
        static string P(string path) => Path.GetFullPath(path).Replace('\\', '/');
        return
        [
            "-S", P(source), "-B", P(buildDir), "-G", "Ninja",
            "-DCMAKE_MAKE_PROGRAM=" + P(tools.Ninja),
            "-DCMAKE_TOOLCHAIN_FILE=" + P(toolchainFile),
            "-DCMAKE_BUILD_TYPE=Release",
            "-DCMAKE_INSTALL_PREFIX=" + P(stage),
            // libraries the board loads: shared, and position-independent also when a static part goes into one
            "-DBUILD_SHARED_LIBS=ON",
            "-DCMAKE_POSITION_INDEPENDENT_CODE=ON",
            "-DBUILD_TESTING=OFF",
            // projects written for CMake 2.x/3.0-3.4 still configure with CMake 4
            "-DCMAKE_POLICY_VERSION_MINIMUM=3.5",
            // CMake 4.5's names: it calls -Wno-dev and --no-warn-unused-cli deprecated in every log
            "-Wno-author", "-Wno-unused-cli",
        ];
    }

    /// <summary><c>[26/42]</c> at the start of a Ninja line: the steps done and all steps.</summary>
    public static (int Done, int Total)? NinjaProgress(string line)
    {
        var m = Regex.Match(line, @"^\s*\[(\d+)/(\d+)\]");
        return m.Success && int.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, out var done) && int.TryParse(m.Groups[2].Value, CultureInfo.InvariantCulture, out var total) && total > 0
            ? (done, total) : null;
    }

    /// <summary>
    /// The line that says what went wrong: the compiler's first <c>error:</c>, CMake's first error with the line after
    /// it (the message), or the step Ninja stopped at. Null when there is none.
    /// </summary>
    public static string? FirstError(IReadOnlyList<string> lines)
    {
        var compiler = lines.FirstOrDefault(l => Regex.IsMatch(l, @"(^|\s|:)(fatal )?error:", RegexOptions.IgnoreCase) && !l.TrimStart().StartsWith("FAILED:", StringComparison.Ordinal));
        if (compiler is not null)
            return Shorten(compiler.Trim());
        var cmake = lines.Select((l, i) => (l, i)).FirstOrDefault(x => x.l.StartsWith("CMake Error", StringComparison.Ordinal));
        if (cmake.l is not null)
        {
            var message = lines.Skip(cmake.i + 1).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
            return Shorten(message is null ? cmake.l.Trim() : $"{cmake.l.Trim()} {message}");
        }
        var failed = lines.FirstOrDefault(l => l.TrimStart().StartsWith("FAILED:", StringComparison.Ordinal));
        if (failed is not null)
            return Shorten(failed.Trim());
        var undefined = lines.FirstOrDefault(l => l.Contains("undefined reference", StringComparison.Ordinal) || l.Contains("cannot find -l", StringComparison.Ordinal));
        return undefined is null ? null : Shorten(undefined.Trim());
    }

    private static string Shorten(string line) => line.Length <= 240 ? line : line[..239] + "…";

    /// <summary>
    /// Sets the project up for the board, compiles it and installs it into <c>&lt;work&gt;\stage</c>, stripped. The build
    /// folder stays for the next build of the same source (only what changed is compiled again). Every line of output goes
    /// to <paramref name="onLine"/> and <c>&lt;work&gt;\build.log</c>; <paramref name="progress"/> gets
    /// <c>configure</c>, then <c>compile</c> with Ninja's counts.
    /// </summary>
    public static async Task<LibraryBuildOutput> BuildAsync(BuildTools tools, SourceFolder source, string work, string? boardSysroot,
        Action<string>? onLine, IProgress<(string Step, long Done, long Total)>? progress, CancellationToken ct)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Directory.CreateDirectory(work);
        var buildDir = Path.Combine(work, "build");
        var stage = Path.Combine(work, "stage");
        var temp = Directory.CreateDirectory(Path.Combine(work, "tmp")).FullName;
        var logPath = Path.Combine(work, "build.log");
        // another source in the same folder: CMake refuses a build folder made for another source
        var sourceRecord = Path.Combine(work, "source.txt");
        if (File.Exists(sourceRecord) && !string.Equals(File.ReadAllText(sourceRecord).Trim(), source.Path, StringComparison.OrdinalIgnoreCase))
            DeleteFolder(buildDir);
        File.WriteAllText(sourceRecord, source.Path);
        DeleteFolder(stage);
        // written only when it changes: CMake sets the project up again when the file is newer than its cache
        var toolchain = Path.Combine(work, ToolchainFileName);
        var toolchainText = ToolchainFile(tools, boardSysroot);
        if (!File.Exists(toolchain) || await File.ReadAllTextAsync(toolchain, ct).ConfigureAwait(false) != toolchainText)
            await File.WriteAllTextAsync(toolchain, toolchainText, ct).ConfigureAwait(false);

        var environment = new Dictionary<string, string> { ["TMP"] = temp, ["TEMP"] = temp, ["TMPDIR"] = temp };
        await using var log = new StreamWriter(logPath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
        var lines = new List<string>();
        void Line(string text)
        {
            lock (lines)
            {
                lines.Add(text);
                log.WriteLine(text);
            }
            onLine?.Invoke(text);
        }

        progress?.Report(("configure", 0, 0));
        var configure = await RunAsync(tools.Cmake, ConfigureArguments(tools, source.Path, buildDir, toolchain, stage), work, environment, Line, ct).ConfigureAwait(false);
        if (configure != 0)
            throw new BoardLibraryException("configure", "보드용으로 설정하지 못했어요",
                (FirstError(Copy(lines)) is { } e ? e + " " : "") + "필요한 라이브러리가 있으면, 미리 만든 것을 찾아 넣을 때 PC에 개발 파일(헤더)도 받아 두고 다시 해 주세요.",
                Tail(lines));

        progress?.Report(("compile", 0, 0));
        lock (lines)
            lines.Clear();
        var jobs = Math.Max(1, Environment.ProcessorCount).ToString(CultureInfo.InvariantCulture);
        var compile = await RunAsync(tools.Cmake, ["--build", buildDir.Replace('\\', '/'), "--parallel", jobs], work, environment, text =>
        {
            Line(text);
            if (NinjaProgress(text) is { } p)
                progress?.Report(("compile", p.Done, p.Total));
        }, ct).ConfigureAwait(false);
        if (compile != 0)
            throw new BoardLibraryException("compile", "컴파일하지 못했어요",
                (FirstError(Copy(lines)) is { } e ? e + " " : "") + "전체 내용은 로그에 있어요.", Tail(lines));

        lock (lines)
            lines.Clear();
        var install = await RunAsync(tools.Cmake, ["--install", buildDir.Replace('\\', '/'), "--strip"], work, environment, Line, ct).ConfigureAwait(false);
        var libraries = SharedLibraries(stage);
        if (install != 0 || libraries.Count == 0)
        {
            // a project without install rules: its libraries from the build folder, stripped here
            var built = SharedLibraries(buildDir);
            if (built.Count > 0)
            {
                Directory.CreateDirectory(Path.Combine(stage, "lib"));
                foreach (var file in built)
                {
                    var copy = Path.Combine(stage, "lib", Path.GetFileName(file));
                    File.Copy(file, copy, overwrite: true);
                    await RunAsync(tools.Tool("strip"), ["--strip-unneeded", copy], work, environment, Line, ct).ConfigureAwait(false);
                }
                libraries = SharedLibraries(stage);
            }
        }
        if (libraries.Count == 0)
            throw new BoardLibraryException("compile", "보드에 넣을 공유 라이브러리(.so)가 나오지 않았어요",
                "이 프로젝트는 공유 라이브러리를 만들지 않아요. CMakeLists.txt의 add_library가 STATIC으로 고정돼 있는지 확인해 주세요.", Tail(lines));
        return new LibraryBuildOutput(stage, libraries, logPath, watch.Elapsed);
    }

    private static List<string> Copy(List<string> lines)
    {
        lock (lines)
            return [.. lines];
    }

    private static string Tail(List<string> lines)
    {
        lock (lines)
            return string.Join("\n", lines.TakeLast(40));
    }

    private static async Task<int> RunAsync(string program, IReadOnlyList<string> arguments, string work, IReadOnlyDictionary<string, string> environment,
        Action<string> onLine, CancellationToken ct)
    {
        var runner = new ToolRunner(new EngineLayout(work, work));
        var request = new ToolRunRequest
        {
            WorkingDirectory = work, PycacheDirectory = Path.Combine(work, "tmp"), Environment = environment, StallTimeout = TimeSpan.FromMinutes(10),
        };
        var run = await runner.RunAsync(new ToolInvocation(ToolKind.Native, program, arguments, Path.GetFileNameWithoutExtension(program)), request,
            e =>
            {
                if (e is OutputLineEvent { IsUpdate: false } line)
                    onLine(line.Text.TrimEnd());
            }, ct).ConfigureAwait(false);
        if (run.Cancelled)
            throw new OperationCanceledException(ct);
        return run.ExitCode;
    }

    /// <summary>The AArch64 shared libraries under a folder (not in <c>CMakeFiles</c>, not programs), one per path.</summary>
    public static IReadOnlyList<string> SharedLibraries(string folder)
    {
        if (!Directory.Exists(folder))
            return [];
        var found = new List<string>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.so*", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "CMakeFiles" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || !Regex.IsMatch(Path.GetFileName(file), @"\.so(\.\d+)*$"))
                continue;
            var head = new byte[64];
            using (var stream = File.OpenRead(file))
                if (stream.Read(head, 0, head.Length) < head.Length || !ElfLibrary.LooksLikeElf(head))
                    continue;
            if (ElfLibrary.TryParse(File.ReadAllBytes(file)) is { IsAArch64: true, Type: 3 })
                found.Add(file);
        }
        return found;
    }

    /// <summary>
    /// What goes to the board from a build: each library once, under its soname (the loader looks for that name; ldconfig
    /// does not need the other names), in <c>lib/</c>, and the project's license as its copyright file.
    /// </summary>
    public static IReadOnlyList<DebFile.Entry> BoardEntries(IReadOnlyList<string> libraries, string id, string? sourceFolder)
    {
        var entries = new List<DebFile.Entry>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        // the real file first (libfoo.so.1.2.3), then its other names, which are links or copies of it
        foreach (var file in libraries.OrderByDescending(f => Path.GetFileName(f).Length).ThenBy(f => f, StringComparer.Ordinal))
        {
            var data = File.ReadAllBytes(file);
            var name = ElfLibrary.TryParse(data)?.SoName ?? Path.GetFileName(file);
            if (!names.Add(name) || name.Contains('/'))
                continue;
            entries.Add(new DebFile.Entry("lib/" + name, TarEntryType.RegularFile, data, null, (UnixFileMode)0b110_100_100));
        }
        if (sourceFolder is not null && LicenseOf(sourceFolder) is { } license)
            entries.Add(new DebFile.Entry($"usr/share/doc/{id}/copyright", TarEntryType.RegularFile, File.ReadAllBytes(license), null, (UnixFileMode)0b110_100_100));
        return entries;
    }

    /// <summary>
    /// Packs what a build made for the board after reading its files against the board's libraries (the ones the app put
    /// there count: a build may use a library put there before). A library the board has itself is not sent (it would stand
    /// in for the board's own in every program). Nothing is sent yet.
    /// </summary>
    public static async Task<PreparedLibrary> PrepareAsync(BoardLibraryInstaller board, LibraryBuildOutput output, SourceFolder source, string id,
        BoardLibraryFacts facts, string folder, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var (entries, leftOut) = BoardLibraryInstaller.WithoutBoardLibraries(BoardEntries(output.Libraries, id, source.Path), facts);
        if (!entries.Any(e => e.Path.StartsWith("lib/", StringComparison.Ordinal)))
            throw new BoardLibraryException("fit", "보드에 이미 같은 라이브러리가 있어요",
                $"{string.Join(", ", leftOut)}은(는) 보드에 원래 있어요. 보드에 있는 것을 그대로 쓰면 돼요.");
        var fit = await board.CheckAsync(BoardLibraryInstaller.ElfFiles(entries), facts, Path.Combine(folder, "from-board"), ct, appLibraries: true).ConfigureAwait(false);
        if (!fit.Fits)
            throw new BoardLibraryException("fit", "보드와 맞지 않아서 넣지 않았어요",
                fit.Problems[0] + (fit.Problems.Count > 1 ? $" 외 {fit.Problems.Count - 1}개" : "") + ". 보드는 그대로예요.", string.Join("\n", fit.Problems));
        var archive = Path.Combine(folder, id + ".tar.gz");
        var bytes = BoardLibraryInstaller.WriteArchive(archive, entries);
        var info = new BoardLibraryInfo
        {
            Id = id, Kind = "c", Title = source.Name, Version = source.Version, Source = "build",
            LibDirs = [.. BoardLibraryInstaller.LibDirsOf(id, entries)],
            Installed = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture), Bytes = bytes,
        };
        return new PreparedLibrary(info, archive, fit) { Entries = entries, LeftOut = leftOut };
    }

    /// <summary>The license file at the top of a source tree (LICENSE, COPYING …), or null.</summary>
    public static string? LicenseOf(string sourceFolder)
    {
        if (!Directory.Exists(sourceFolder))
            return null;
        string[] names = ["LICENSE", "LICENSE.txt", "LICENSE.md", "COPYING", "COPYING.txt", "COPYRIGHT", "LICENCE"];
        return names.Select(n => Path.Combine(sourceFolder, n)).FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// Copies what a build installed into the PC's copy of the board (<c>&lt;workspace&gt;\board-sysroot\usr</c>): headers,
    /// libraries, CMake package files, so that other builds and the user's own programs find them. Returns the
    /// <c>-l</c> names of the shared libraries.
    /// </summary>
    public static IReadOnlyList<string> WriteSysroot(string stage, string boardSysroot)
    {
        var usr = Path.Combine(boardSysroot, "usr");
        foreach (var part in new[] { "include", "lib" })
        {
            var from = Path.Combine(stage, part);
            if (!Directory.Exists(from))
                continue;
            foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(usr, part, Path.GetRelativePath(from, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var lib in SharedLibraries(Path.Combine(stage, "lib")))
            if (Regex.Match(Path.GetFileName(lib), @"^lib(.+?)\.so(\.\d+)*$") is { Success: true } m)
                names.Add(m.Groups[1].Value);
        return [.. names];
    }

    private static void DeleteFolder(string folder)
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
    }
}
