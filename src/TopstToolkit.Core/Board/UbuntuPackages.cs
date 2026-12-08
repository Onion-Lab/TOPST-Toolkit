using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using TopstToolkit.Core.Components;

namespace TopstToolkit.Core.Board;

/// <summary>One alternative of a <c>Depends</c> entry: <c>libssl3 (&gt;= 3.0.0)</c>.</summary>
public sealed record DebRelation(string Name, string? Operator = null, string? Version = null);

/// <summary>A binary package of the Ubuntu 22.04 arm64 archive, from its <c>Packages</c> index.</summary>
public sealed record DebPackage
{
    public required string Name { get; init; }
    public required string Version { get; init; }
    public string Architecture { get; init; } = "";
    public string Section { get; init; } = "";
    public string Source { get; init; } = "";
    public string Description { get; init; } = "";
    public string Homepage { get; init; } = "";
    /// <summary>Path under the mirror: <c>pool/main/m/mosquitto/libmosquitto1_2.0.11-1ubuntu1_arm64.deb</c>.</summary>
    public string Filename { get; init; } = "";
    public long Size { get; init; }
    public string Sha256 { get; init; } = "";
    public long InstalledKb { get; init; }
    /// <summary>Entries of <c>Pre-Depends</c> and <c>Depends</c>, each a list of alternatives.</summary>
    public IReadOnlyList<IReadOnlyList<DebRelation>> Depends { get; init; } = [];
    public IReadOnlyList<string> Provides { get; init; } = [];
    public string Suite { get; init; } = "";

    /// <summary>A library package in Debian's sense: <c>libs</c> section or the name of one (<c>zlib1g</c> is in <c>libs</c>).</summary>
    public bool IsLibrary => Section.EndsWith("libs", StringComparison.Ordinal) || (Name.StartsWith("lib", StringComparison.Ordinal) && !IsDevelopment);
    public bool IsDevelopment => Name.EndsWith("-dev", StringComparison.Ordinal) || Section.EndsWith("libdevel", StringComparison.Ordinal);
    public string FileName => Path.GetFileName(Filename);

    /// <summary>
    /// The sonames Debian's naming promises for a library package (policy 8.1): <c>libmosquitto1</c> → <c>libmosquitto.so.1</c>,
    /// <c>libpng16-16</c> → <c>libpng16.so.16</c>, <c>zlib1g</c> → <c>libz.so.1</c>. A guess until the package's own files are read.
    /// </summary>
    public IReadOnlyList<string> GuessedSoNames()
    {
        if (KnownSoNames.TryGetValue(Name, out var known))
            return known;
        var m = Regex.Match(Name, @"^(lib.*?[^\d.-])(\d[\d.]*[a-z]?)$");          // libmosquitto1, libssl3, libcjson1
        if (m.Success)
            return [$"{m.Groups[1].Value}.so.{m.Groups[2].Value}"];
        m = Regex.Match(Name, @"^(lib.*\d)-(\d[\d.]*[a-z]?)$");                    // libpng16-16, libpaho-mqttpp3-1
        if (m.Success)
            return [$"{m.Groups[1].Value}.so.{m.Groups[2].Value}"];
        return [];
    }

    private static readonly Dictionary<string, string[]> KnownSoNames = new(StringComparer.Ordinal)
    {
        ["libc6"] = ["libc.so.6", "libm.so.6", "libdl.so.2", "libpthread.so.0", "librt.so.1"],
        ["libgcc-s1"] = ["libgcc_s.so.1"],
        ["libstdc++6"] = ["libstdc++.so.6"],
        ["zlib1g"] = ["libz.so.1"],
        ["libssl3"] = ["libssl.so.3", "libcrypto.so.3"],
        ["libzstd1"] = ["libzstd.so.1"],
        ["liblzma5"] = ["liblzma.so.5"],
        ["libbz2-1.0"] = ["libbz2.so.1.0"],
        ["libjpeg-turbo8"] = ["libjpeg.so.8"],
        ["libjpeg8"] = ["libjpeg.so.8"],
    };
}

/// <summary>Debian's version order (<c>dpkg --compare-versions</c>): epoch, upstream and revision, with <c>~</c> before everything.</summary>
public static class DebVersion
{
    /// <summary>The version people know: <c>2.0.11</c> for <c>2.0.11-1ubuntu1</c>, <c>1.2.11.dfsg</c> for <c>1:1.2.11.dfsg-2ubuntu9</c>.</summary>
    public static string Upstream(string v)
    {
        var colon = v.IndexOf(':');
        if (colon > 0)
            v = v[(colon + 1)..];
        var dash = v.LastIndexOf('-');
        return dash > 0 ? v[..dash] : v;
    }

    public static int Compare(string a, string b)
    {
        var (ea, ua, ra) = Split(a);
        var (eb, ub, rb) = Split(b);
        if (ea != eb)
            return ea.CompareTo(eb);
        var c = ComparePart(ua, ub);
        return c != 0 ? c : ComparePart(ra, rb);
    }

    private static (long Epoch, string Upstream, string Revision) Split(string v)
    {
        long epoch = 0;
        var colon = v.IndexOf(':');
        if (colon > 0 && long.TryParse(v[..colon], out var e))
        {
            epoch = e;
            v = v[(colon + 1)..];
        }
        var dash = v.LastIndexOf('-');
        return dash > 0 ? (epoch, v[..dash], v[(dash + 1)..]) : (epoch, v, "0");
    }

    private static int Order(char c) => c == '~' ? -1 : char.IsAsciiLetter(c) ? c : c + 256;

    private static int ComparePart(string a, string b)
    {
        int i = 0, j = 0;
        while (i < a.Length || j < b.Length)
        {
            // the non-digit run: letters before other characters, '~' before the end
            while ((i < a.Length && !char.IsAsciiDigit(a[i])) || (j < b.Length && !char.IsAsciiDigit(b[j])))
            {
                var ca = i < a.Length && !char.IsAsciiDigit(a[i]) ? Order(a[i]) : 0;
                var cb = j < b.Length && !char.IsAsciiDigit(b[j]) ? Order(b[j]) : 0;
                if (ca != cb)
                    return ca.CompareTo(cb);
                if (i < a.Length && !char.IsAsciiDigit(a[i])) i++;
                if (j < b.Length && !char.IsAsciiDigit(b[j])) j++;
            }
            // the digit run, as a number
            long na = 0, nb = 0;
            while (i < a.Length && char.IsAsciiDigit(a[i])) na = na * 10 + (a[i++] - '0');
            while (j < b.Length && char.IsAsciiDigit(b[j])) nb = nb * 10 + (b[j++] - '0');
            if (na != nb)
                return na.CompareTo(nb);
        }
        return 0;
    }
}

/// <summary>What a library brings with it: the packages to put on the board, and those the board has already.</summary>
public sealed record DebClosure(DebPackage Root, IReadOnlyList<DebPackage> Install, IReadOnlyList<DebPackage> OnBoard,
    IReadOnlyList<string> NotFound, IReadOnlyList<DebPackage> Skipped)
{
    public long DownloadBytes => Install.Sum(p => p.Size);
}

/// <summary>Progress of fetching the index or packages: what, how many bytes of how many.</summary>
public sealed record UbuntuProgress(string Step, long Done = 0, long Total = 0);

/// <summary>
/// The Ubuntu 22.04 (jammy) arm64 archive the board's own apt points to (design §11 2026-11-28): the <c>Packages</c>
/// indexes of <c>main</c> and <c>universe</c> for jammy, jammy-updates and jammy-security over HTTPS, each checked against
/// the SHA-256 its suite's <c>InRelease</c> gives, kept on the PC and read again only when the suite changed.
/// </summary>
public sealed class UbuntuArchive
{
    public const string Mirror = "https://ports.ubuntu.com/ubuntu-ports/";
    public static readonly string[] Suites = ["jammy", "jammy-updates", "jammy-security"];
    public static readonly string[] Components = ["main", "universe"];
    /// <summary>How long a downloaded index is used before the suite is asked again.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromDays(3);

    private readonly Dictionary<string, DebPackage> _packages;
    private readonly Dictionary<string, List<string>> _providers;

    private UbuntuArchive(Dictionary<string, DebPackage> packages, Dictionary<string, List<string>> providers)
    {
        _packages = packages;
        _providers = providers;
    }

    public IReadOnlyDictionary<string, DebPackage> Packages => _packages;
    public int Count => _packages.Count;

    public DebPackage? Get(string name) => _packages.GetValueOrDefault(name);

    // ---------------------------------------------------------------- reading

    /// <summary>Reads <c>Packages</c> texts (suite, text); the newest version of each name wins.</summary>
    public static UbuntuArchive Parse(IEnumerable<(string Suite, TextReader Text)> indexes)
    {
        var packages = new Dictionary<string, DebPackage>(StringComparer.Ordinal);
        foreach (var (suite, text) in indexes)
            foreach (var p in ReadParagraphs(text, suite))
                if (p.Architecture is "arm64" or "all"
                    && (!packages.TryGetValue(p.Name, out var have) || DebVersion.Compare(p.Version, have.Version) > 0))
                    packages[p.Name] = p;
        var providers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var p in packages.Values)
            foreach (var virtualName in p.Provides)
            {
                if (!providers.TryGetValue(virtualName, out var list))
                    providers[virtualName] = list = [];
                list.Add(p.Name);
            }
        return new UbuntuArchive(packages, providers);
    }

    private static IEnumerable<DebPackage> ReadParagraphs(TextReader text, string suite)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        string? key = null;
        string? line;
        while (true)
        {
            line = text.ReadLine();
            if (line is null || line.Length == 0)
            {
                if (fields.Count > 0 && Make(fields, suite) is { } p)
                    yield return p;
                fields.Clear();
                key = null;
                if (line is null)
                    yield break;
                continue;
            }
            if (line[0] is ' ' or '\t')
                continue;     // a continuation line (the long description): not needed
            var colon = line.IndexOf(':');
            if (colon <= 0)
                continue;
            key = line[..colon];
            if (key is "Package" or "Version" or "Architecture" or "Section" or "Source" or "Description" or "Homepage"
                or "Filename" or "Size" or "SHA256" or "Installed-Size" or "Depends" or "Pre-Depends" or "Provides")
                fields[key] = line[(colon + 1)..].Trim();
        }
    }

    private static DebPackage? Make(Dictionary<string, string> f, string suite)
    {
        if (!f.TryGetValue("Package", out var name) || !f.TryGetValue("Version", out var version))
            return null;
        var depends = new List<IReadOnlyList<DebRelation>>();
        foreach (var field in new[] { "Pre-Depends", "Depends" })
            if (f.TryGetValue(field, out var text))
                depends.AddRange(ParseRelations(text));
        var source = f.GetValueOrDefault("Source", name);
        var space = source.IndexOf(' ');
        return new DebPackage
        {
            Name = name, Version = version, Suite = suite,
            Architecture = f.GetValueOrDefault("Architecture", ""), Section = f.GetValueOrDefault("Section", ""),
            Source = space > 0 ? source[..space] : source, Description = f.GetValueOrDefault("Description", ""),
            Homepage = f.GetValueOrDefault("Homepage", ""), Filename = f.GetValueOrDefault("Filename", ""),
            Size = long.TryParse(f.GetValueOrDefault("Size"), out var size) ? size : 0, Sha256 = f.GetValueOrDefault("SHA256", ""),
            InstalledKb = long.TryParse(f.GetValueOrDefault("Installed-Size"), out var kb) ? kb : 0,
            Depends = depends,
            Provides = f.TryGetValue("Provides", out var provides)
                ? [.. provides.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(p => p.Split(' ')[0])]
                : [],
        };
    }

    /// <summary><c>libc6 (&gt;= 2.34), libssl3 | libssl1.1, foo:any</c> → entries of alternatives.</summary>
    public static IReadOnlyList<IReadOnlyList<DebRelation>> ParseRelations(string text)
    {
        var entries = new List<IReadOnlyList<DebRelation>>();
        foreach (var entry in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var alternatives = new List<DebRelation>();
            foreach (var alt in entry.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var m = Regex.Match(alt, @"^([A-Za-z0-9.+-]+)(?::[a-z0-9]+)?\s*(?:\(\s*([<>=]+)\s*([^)\s]+)\s*\))?");
                if (m.Success)
                    alternatives.Add(new DebRelation(m.Groups[1].Value, m.Groups[2].Success ? m.Groups[2].Value : null, m.Groups[3].Success ? m.Groups[3].Value : null));
            }
            if (alternatives.Count > 0)
                entries.Add(alternatives);
        }
        return entries;
    }

    // ---------------------------------------------------------------- finding

    /// <summary>
    /// Libraries for a word: the name first (<c>mosquitto</c> → <c>libmosquitto1</c>), then the description. Development,
    /// debug and documentation packages are left out; the C/C++ libraries come before other packages.
    /// </summary>
    public IReadOnlyList<DebPackage> Search(string query, int max = 8)
    {
        var q = query.Trim().ToLowerInvariant();
        if (q.Length < 2)
            return [];
        var scored = new List<(DebPackage Package, int Score)>();
        foreach (var p in _packages.Values)
        {
            if (p.Architecture != "arm64" || p.IsDevelopment || p.Name.EndsWith("-dbg", StringComparison.Ordinal)
                || p.Name.EndsWith("-doc", StringComparison.Ordinal) || p.Name.StartsWith("python3-", StringComparison.Ordinal)
                || p.Description.Contains("transitional", StringComparison.OrdinalIgnoreCase))
                continue;
            var name = p.Name;
            int score;
            if (name == q || Regex.IsMatch(name, $"^lib{Regex.Escape(q)}[\\d.-]*[a-z]?$")) score = 100;
            else if (name.StartsWith("lib" + q, StringComparison.Ordinal)) score = 80;
            else if (name.Contains(q, StringComparison.Ordinal)) score = 60;
            else if (p.Description.Contains(q, StringComparison.OrdinalIgnoreCase)) score = 30;
            else continue;
            if (!p.IsLibrary)
                score -= 25;
            scored.Add((p, score));
        }
        return [.. scored.OrderByDescending(s => s.Score).ThenBy(s => s.Package.Name.Length).ThenBy(s => s.Package.Name, StringComparer.Ordinal)
            .Take(max).Select(s => s.Package)];
    }

    /// <summary>Python packages the archive knows for a word (<c>python3-paho-mqtt</c>), as PyPI names (<c>paho-mqtt</c>).</summary>
    public IReadOnlyList<string> PythonNames(string query, int max = 3)
    {
        var q = query.Trim().ToLowerInvariant();
        return [.. _packages.Values
            .Where(p => p.Name.StartsWith("python3-", StringComparison.Ordinal) && !p.Name.EndsWith("-doc", StringComparison.Ordinal)
                        && (p.Name.Contains(q, StringComparison.Ordinal) || p.Description.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(p => p.Name.Contains(q, StringComparison.Ordinal) ? 0 : 1).ThenBy(p => p.Name.Length)
            .Select(p => p.Name["python3-".Length..]).Take(max)];
    }

    /// <summary>The <c>-dev</c> package with the headers of a library (same source, depends on it): <c>libmosquitto1</c> → <c>libmosquitto-dev</c>.</summary>
    public DebPackage? DevelopmentOf(DebPackage library) =>
        _packages.Values.Where(p => p.Source == library.Source && p.IsDevelopment && p.Architecture == "arm64"
                                    && p.Depends.Any(e => e.Any(r => r.Name == library.Name)))
            .OrderBy(p => p.Name.Length).FirstOrDefault();

    /// <summary>
    /// The packages a library needs, depth first. A dependency the board has (<paramref name="onBoard"/>, a guess from
    /// its soname until its files are read) is not followed; of alternatives the first the board has, else the first
    /// the archive has, is taken. Packages that are not arm64 libraries (data, tools) are skipped and reported.
    /// </summary>
    public DebClosure Resolve(DebPackage root, Func<DebPackage, bool> onBoard)
    {
        var install = new List<DebPackage>();
        var already = new List<DebPackage>();
        var skipped = new List<DebPackage>();
        var notFound = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Visit(DebPackage p, bool isRoot)
        {
            if (!seen.Add(p.Name))
                return;
            if (!isRoot && onBoard(p))
            {
                already.Add(p);
                return;
            }
            if (!isRoot && (p.Architecture != "arm64" || !p.IsLibrary))
            {
                skipped.Add(p);
                return;
            }
            install.Add(p);
            foreach (var entry in p.Depends)
            {
                DebPackage? pick = null;
                foreach (var alt in entry)
                {
                    var candidates = _packages.TryGetValue(alt.Name, out var real) ? [real]
                        : _providers.TryGetValue(alt.Name, out var names) ? names.Select(n => _packages[n]).ToList() : [];
                    var onBoardOne = candidates.FirstOrDefault(onBoard);
                    if (onBoardOne is not null)
                    {
                        pick = onBoardOne;
                        break;
                    }
                    pick ??= candidates.FirstOrDefault();
                }
                if (pick is null)
                    notFound.Add(entry[0].Name);
                else
                    Visit(pick, false);
            }
        }
        Visit(root, true);
        return new DebClosure(root, install, already, notFound, skipped);
    }

    // ---------------------------------------------------------------- downloading

    /// <summary>The index file of a suite and component on the PC: <c>jammy-updates_main_Packages.gz</c>.</summary>
    public static string IndexFile(string folder, string suite, string component) => Path.Combine(folder, $"{suite}_{component}_Packages.gz");

    /// <summary>
    /// The archive from the PC's copy, fetching what changed (or everything the first time). <paramref name="refresh"/>
    /// asks the suites even when the copy is younger than <see cref="Fresh"/>.
    /// </summary>
    public static async Task<UbuntuArchive> LoadAsync(string folder, HttpClient http, IProgress<UbuntuProgress>? progress = null,
        bool refresh = false, CancellationToken ct = default)
    {
        Directory.CreateDirectory(folder);
        var wanted = new List<(string Suite, string Component, string Path)>();
        foreach (var suite in Suites)
            foreach (var component in Components)
                wanted.Add((suite, component, IndexFile(folder, suite, component)));
        var stale = refresh || wanted.Any(w => !File.Exists(w.Path) || DateTime.UtcNow - File.GetLastWriteTimeUtc(w.Path) > Fresh);
        if (stale)
            await UpdateAsync(folder, http, wanted, progress, ct).ConfigureAwait(false);
        progress?.Report(new UbuntuProgress("read"));
        return await Task.Run(() =>
        {
            var readers = new List<(string, TextReader)>();
            try
            {
                foreach (var (suite, _, path) in wanted)
                    readers.Add((suite, new StreamReader(new GZipStream(File.OpenRead(path), CompressionMode.Decompress), Encoding.UTF8)));
                return Parse(readers);
            }
            finally
            {
                foreach (var (_, reader) in readers)
                    reader.Dispose();
            }
        }, ct).ConfigureAwait(false);
    }

    private static async Task UpdateAsync(string folder, HttpClient http, List<(string Suite, string Component, string Path)> wanted,
        IProgress<UbuntuProgress>? progress, CancellationToken ct)
    {
        // what each file must be, from its suite's InRelease (fetched over HTTPS from the same mirror)
        var expected = new Dictionary<string, (string Sha256, long Size)>(StringComparer.Ordinal);
        foreach (var suite in Suites)
        {
            var release = await http.GetStringAsync($"{Mirror}dists/{suite}/InRelease", ct).ConfigureAwait(false);
            foreach (var component in Components)
            {
                var m = Regex.Match(release, $@"^\s*([0-9a-f]{{64}})\s+(\d+)\s+{Regex.Escape(component)}/binary-arm64/Packages\.gz\s*$", RegexOptions.Multiline);
                if (!m.Success)
                    throw new InvalidDataException($"{suite} InRelease has no SHA-256 for {component}/binary-arm64/Packages.gz");
                expected[$"{suite}/{component}"] = (m.Groups[1].Value, long.Parse(m.Groups[2].Value));
            }
        }
        var total = expected.Values.Sum(e => e.Size);
        long done = 0;
        foreach (var (suite, component, path) in wanted)
        {
            var (sha, size) = expected[$"{suite}/{component}"];
            if (File.Exists(path) && new FileInfo(path).Length == size && await Sha256Async(path, ct).ConfigureAwait(false) == sha)
            {
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                done += size;
                progress?.Report(new UbuntuProgress("index", done, total));
                continue;
            }
            var part = path + ".part";
            using (var response = await http.GetAsync($"{Mirror}dists/{suite}/{component}/binary-arm64/Packages.gz", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                var buffer = new byte[1 << 16];
                int n;
                while ((n = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    done += n;
                    progress?.Report(new UbuntuProgress("index", done, total));
                }
            }
            if (await Sha256Async(part, ct).ConfigureAwait(false) != sha)
            {
                File.Delete(part);
                throw new InvalidDataException($"{suite}/{component} Packages.gz does not match its InRelease");
            }
            File.Move(part, path, overwrite: true);
        }
    }

    internal static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)).ToLowerInvariant();
    }

    /// <summary>A package file as a download of the component installer (checked by the SHA-256 of the index).</summary>
    public static DownloadSpec DownloadOf(DebPackage p) => new()
    {
        Id = "deb-" + p.Name, Name = $"{p.Name} {p.Version}", Url = Mirror + p.Filename, Sha256 = p.Sha256, Bytes = p.Size,
        License = "Ubuntu (패키지마다 다름)", LicenseUrl = CopyrightUrl(p),
    };

    /// <summary>The package's copyright file on Ubuntu's changelog server: <c>…/pool/main/m/mosquitto/mosquitto_2.0.11-1ubuntu1/copyright</c>.</summary>
    public static string CopyrightUrl(DebPackage p)
    {
        var slash = p.Filename.LastIndexOf('/');
        var folder = slash > 0 ? p.Filename[..slash] : "pool";
        var version = p.Version.Contains(':') ? p.Version[(p.Version.IndexOf(':') + 1)..] : p.Version;
        return $"https://changelogs.ubuntu.com/changelogs/{folder}/{p.Source}_{version}/copyright";
    }
}

/// <summary>
/// The files of a <c>.deb</c>, read on the PC with Windows' own tar (bsdtar reads the <c>ar</c> container and the
/// zstd or xz inside): the data part is repacked to a gzip tar, so that symbolic links stay entries and never have
/// to exist on Windows.
/// </summary>
public static class DebFile
{
    public static string Tar => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "tar.exe");

    /// <summary>The package's files as a gzip tar next to it (made once): <c>&lt;deb&gt;.data.tar.gz</c>.</summary>
    public static async Task<string> DataAsync(string deb, CancellationToken ct = default)
    {
        var target = deb + ".data.tar.gz";
        if (File.Exists(target) && File.GetLastWriteTimeUtc(target) >= File.GetLastWriteTimeUtc(deb))
            return target;
        var work = Directory.CreateDirectory(deb + ".x").FullName;
        try
        {
            await RunTarAsync(work, ["-xf", deb], ct).ConfigureAwait(false);
            var data = Directory.EnumerateFiles(work, "data.tar*").FirstOrDefault()
                       ?? throw new InvalidDataException($"{Path.GetFileName(deb)} has no data part");
            await RunTarAsync(work, ["-czf", target + ".part", "@" + Path.GetFileName(data)], ct).ConfigureAwait(false);
            File.Move(target + ".part", target, overwrite: true);
            return target;
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task RunTarAsync(string folder, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(Tar) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true, WorkingDirectory = folder };
        foreach (var a in arguments)
            psi.ArgumentList.Add(a);
        using var process = Process.Start(psi) ?? throw new IOException("could not start tar.exe");
        var stderr = process.StandardError.ReadToEndAsync(ct);
        _ = process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new IOException($"tar {string.Join(' ', arguments)}: {(await stderr.ConfigureAwait(false)).Trim()}");
    }

    /// <summary>One entry of a package: its path without the leading <c>./</c>, a file's bytes or a link's target.</summary>
    public sealed record Entry(string Path, TarEntryType Type, byte[]? Data, string? LinkTarget, UnixFileMode Mode);

    /// <summary>Reads every file and link of a gzip tar made by <see cref="DataAsync"/>.</summary>
    public static IReadOnlyList<Entry> Read(string dataTarGz)
    {
        var entries = new List<Entry>();
        using var gz = new GZipStream(File.OpenRead(dataTarGz), CompressionMode.Decompress);
        using var reader = new TarReader(gz);
        while (reader.GetNextEntry() is { } e)
        {
            var path = e.Name.StartsWith("./", StringComparison.Ordinal) ? e.Name[2..] : e.Name.TrimStart('/');
            if (path.Length == 0)
                continue;
            byte[]? data = null;
            if (e.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile && e.DataStream is { } s)
            {
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                data = ms.ToArray();
            }
            entries.Add(new Entry(path.TrimEnd('/'), e.EntryType, data, e.LinkName.Length > 0 ? e.LinkName : null, e.Mode));
        }
        return entries;
    }
}
