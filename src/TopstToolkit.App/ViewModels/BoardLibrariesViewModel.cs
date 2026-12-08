using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TopstToolkit.App.Controls;
using TopstToolkit.App.Services;
using TopstToolkit.Core.Board;
using TopstToolkit.Core.Components;
using TopstToolkit.Core.Text;
using TopstToolkit.Core.Updates;

namespace TopstToolkit.App.ViewModels;

/// <summary>Where the library card is (docs/mockups/mockup-board-libraries.html ① – ⑥).</summary>
public enum LibraryCardState
{
    /// <summary>Reading what the board has.</summary>
    Loading,
    /// <summary>① / ⑥: the search box over what the app put on the board.</summary>
    Idle,
    /// <summary>Fetching the Ubuntu index (the first time) and asking PyPI.</summary>
    Searching,
    /// <summary>② what was found, each with whether it fits the board.</summary>
    Results,
    /// <summary>④ nothing prebuilt for the word.</summary>
    Missing,
    /// <summary>③ what goes, what stays, does it fit, where — then [넣기 시작].</summary>
    Confirm,
    Installing,
    Failed,
}

/// <summary>A line of ② 찾은 결과. DataContext of <c>Board.LibraryResult</c>.</summary>
public sealed class LibraryResultRow
{
    public LibraryResultRow(LibraryCandidate candidate, BoardLibraryFacts facts)
    {
        Candidate = candidate;
        IsInstalled = facts.Installed.Any(i => i.Id == candidate.Id);
        var parts = new List<string> { BoardLibrariesViewModel.Short(candidate.Summary, 44) };
        if (candidate.IsPython)
        {
            if (!candidate.Fit.Fits)
                parts.Add(candidate.Fit.Problems.FirstOrDefault() ?? "");
            else
            {
                parts.Add($"받기 {BoardLibrariesViewModel.Size(candidate.DownloadBytes)}");
                parts.Add(facts.HasPython ? "앱의 파이썬 3.12에 넣어요" : "앱의 파이썬 3.12가 보드에 있어야 해요");
            }
        }
        else if (!candidate.Fit.Fits)
            parts.Add(candidate.Fit.Problems.FirstOrDefault() ?? "");
        else
        {
            var closure = candidate.Closure!;
            parts.Add($"받기 {BoardLibrariesViewModel.Size(candidate.DownloadBytes)}");
            if (closure.Install.Count > 1)
                parts.Add($"같이 넣을 것 {closure.Install.Count - 1}개");
            if (closure.OnBoard.Count > 0)
                parts.Add($"보드에 이미 있는 것 {closure.OnBoard.Count}개");
        }
        Detail = string.Join(" · ", parts.Where(p => p.Length > 0));
        NeedsPython = candidate.IsPython && candidate.Fit.Fits && !facts.HasPython;
        (FitText, FitKind) = IsInstalled ? ("넣어 둠", ChipKind.Ok)
            : NeedsPython ? ("파이썬 먼저", ChipKind.Warn)
            : candidate.Fit.Fits ? ("보드와 맞음", ChipKind.Ok) : ("보드와 안 맞음", ChipKind.Warn);
        CanPut = candidate.Fit.Fits && !NeedsPython;
        // a C/C++ library whose prebuilt files do not fit: its source can be compiled here (mockup ② "소스로 빌드")
        CanBuildFromSource = !candidate.IsPython && !candidate.Fit.Fits;
    }

    public LibraryCandidate Candidate { get; }
    public string Title => $"{Candidate.Name} {Candidate.Version}";
    public bool IsPython => Candidate.IsPython;
    public string KindText => IsPython ? "파이썬" : "C/C++";
    public string SourceText => IsPython ? "PyPI" : "Ubuntu 22.04";
    public string Detail { get; }
    public string Tip => Candidate.Summary;
    public string FitText { get; }
    public ChipKind FitKind { get; }
    public bool IsInstalled { get; }
    public bool NeedsPython { get; }
    public bool CanPut { get; }
    public bool CanBuildFromSource { get; }
    public string PutLabel => IsInstalled ? "다시 넣기" : "넣기";
}

/// <summary>A line of ⑥ 넣은 라이브러리. DataContext of <c>Board.LibraryInstalled</c>.</summary>
public sealed partial class InstalledLibraryRow : ObservableObject
{
    /// <param name="buildSource">For a library the app compiled: the source folder it came from on this PC (null when unknown here).</param>
    public InstalledLibraryRow(BoardLibraryInfo info, string? buildFlags, string? buildSource = null)
    {
        Info = info;
        BuildFlags = buildFlags ?? "";
        BuildSource = buildSource;
        var size = BoardLibrariesViewModel.Size(info.BoardBytes > 0 ? info.BoardBytes : info.Bytes);
        var when = DateTimeOffset.TryParse(info.Installed, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            ? BoardManageViewModel.When(at, DateTimeOffset.Now) : "";
        var parts = new List<string>();
        if (info.IsPython)
        {
            parts.Add("앱의 파이썬 3.12");
            parts.Add(size);
            if (info.Imports.Count > 0)
                parts.Add("import " + string.Join(", ", info.Imports.Take(3)));
        }
        else if (IsBuild)
        {
            // mockup ⑥: "D:\work\mylib · 124 KB · 오늘 10:31"
            parts.Add(buildSource ?? "이 PC가 아닌 곳에서 빌드함");
            parts.Add(size);
        }
        else
        {
            parts.Add(info.Packages.Count > 1 ? $"같이 넣은 {info.Packages.Count - 1}개 포함 {size}" : size);
            parts.Add("경로 등록됨");
        }
        if (when.Length > 0)
            parts.Insert(info.IsPython || IsBuild ? 2 : 1, when);
        Detail = string.Join(" · ", parts);
    }

    public BoardLibraryInfo Info { get; }
    public string Title => Info.Version.Length > 0 ? $"{Info.Title} {Info.Version}" : Info.Title;
    public bool IsPython => Info.IsPython;
    /// <summary>Compiled on the PC from the user's source (④⑤), not a package.</summary>
    public bool IsBuild => Info.Source == "build";
    public string? BuildSource { get; }
    /// <summary>"다시 빌드": the source folder is known on this PC.</summary>
    public bool CanRebuild => IsBuild && BuildSource is not null;
    public string KindText => IsPython ? "파이썬" : "C/C++";
    public string SourceText => Info.Source switch { "pypi" => "PyPI", "build" => "직접 빌드", _ => "Ubuntu 22.04" };
    public string Detail { get; }
    /// <summary>The compiler flags for building a program on the PC with the development files fetched for it ("" when none).</summary>
    public string BuildFlags { get; }
    public bool HasBuildFlags => BuildFlags.Length > 0;
    [ObservableProperty] private bool _isBusy;
}

/// <summary>
/// 보드 › 유틸리티 › 라이브러리 (design §5.10, docs/mockups/mockup-board-libraries.html): finds a prebuilt library for
/// a word (Ubuntu 22.04 arm64 packages, PyPI), shows whether it fits the board, and puts it there with its library
/// path registered (<c>/etc/ld.so.conf.d/topst-toolkit.conf</c>) or linked into the app's Python.
/// </summary>
public partial class BoardLibrariesViewModel : ObservableObject
{
    private static readonly HttpClient Http = UpdateChecker.CreateHttpClient();
    private static Task<UbuntuArchive>? s_archive;
    private static DateTime s_archiveLoaded;

    private readonly AppServices _services;
    private readonly ShellViewModel _shell;
    private CancellationTokenSource? _cts;
    private BoardLibraryInstaller? _installer;
    private ComponentInstaller? _components;

    public BoardLibrariesViewModel(AppServices services, ShellViewModel shell)
    {
        _services = services;
        _shell = shell;
    }

    private BoardConnection Board => _shell.Board;

    // ---------------------------------------------------------------- state

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLoading), nameof(IsIdle), nameof(IsSearching), nameof(IsResults), nameof(IsMissing), nameof(IsConfirm),
        nameof(IsInstalling), nameof(IsFailed), nameof(IsSelected), nameof(ShowsHelp), nameof(ShowsList), nameof(CanType), nameof(ShowsIndexNote),
        nameof(ShowsSteps), nameof(ShowsBuildLog), nameof(NeedsBuildTools), nameof(CxxPartText), nameof(CxxPartSize), nameof(BuildToolsDownloadText))]
    [NotifyCanExecuteChangedFor(nameof(SearchCommand), nameof(StartPutCommand), nameof(StartBuildCommand))]
    private LibraryCardState _state = LibraryCardState.Idle;

    public bool IsLoading => State == LibraryCardState.Loading;
    public bool IsIdle => State == LibraryCardState.Idle;
    public bool IsSearching => State == LibraryCardState.Searching;
    public bool IsResults => State == LibraryCardState.Results;
    public bool IsMissing => State == LibraryCardState.Missing;
    public bool IsConfirm => State == LibraryCardState.Confirm;
    public bool IsInstalling => State == LibraryCardState.Installing;
    public bool IsFailed => State == LibraryCardState.Failed;
    /// <summary>The card's own part stands out (blue edge) while the user is in the middle of one library.</summary>
    public bool IsSelected => State is LibraryCardState.Confirm or LibraryCardState.Installing or LibraryCardState.Failed;
    /// <summary>The line under the name: what the card is for, while nothing else is going on.</summary>
    public bool ShowsHelp => State is not (LibraryCardState.Installing);
    public bool ShowsList => State is LibraryCardState.Idle or LibraryCardState.Loading;
    public bool CanType => State is not (LibraryCardState.Installing or LibraryCardState.Confirm);
    /// <summary>The note that the first search fetches the Ubuntu index: under the box until then, while nothing else shows.</summary>
    public bool ShowsIndexNote => NeedsIndex && State == LibraryCardState.Idle;
    public bool ShowsSearchBar => SearchFraction >= 0;
    /// <summary>The lines of the install: while it runs, and after a failure that stopped one of them.</summary>
    public bool ShowsSteps => IsInstalling || (IsFailed && Steps.Count > 0);

    /// <summary>What the board has (null until read).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PutText), nameof(BoardFreeText), nameof(HasPython))]
    private BoardLibraryFacts? _facts;

    public bool HasPython => Facts?.HasPython == true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQuery))]
    [NotifyCanExecuteChangedFor(nameof(SearchCommand))]
    private string _query = "";

    public bool HasQuery => Query.Trim().Length > 0;

    [ObservableProperty] private string _searchStep = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsSearchBar))]
    private double _searchFraction = -1;
    [ObservableProperty] private string _resultsHead = "";
    [ObservableProperty] private string _missingTitle = "";
    [ObservableProperty] private string _problem = "";
    [ObservableProperty] private string _errorTitle = "";
    [ObservableProperty] private string _errorHelp = "";
    [ObservableProperty] private double _overall;

    public ObservableCollection<LibraryResultRow> Results { get; } = [];
    public ObservableCollection<InstalledLibraryRow> Installed { get; } = [];
    public ObservableCollection<UtilityStepRow> Steps { get; } = [];

    public bool HasInstalled => Installed.Count > 0;
    public bool HasSysroot => Installed.Any(r => r.HasBuildFlags);
    public string InstalledHead => Installed.Count == 0 ? "" : $"{Installed.Count}개 · {Size(InstalledBytes)}";
    private long InstalledBytes => Installed.Sum(r => r.Info.BoardBytes > 0 ? r.Info.BoardBytes : r.Info.Bytes);

    /// <summary>The first search fetches the Ubuntu index once (about 31 MB); the line under the box says so until then.</summary>
    public bool NeedsIndex => !File.Exists(UbuntuArchive.IndexFile(IndexFolder, "jammy", "universe"));

    // ---------------------------------------------------------------- the right column

    public string PutText => Facts is null ? IsLoading ? "확인 중" : "없음" : Installed.Count == 0 ? "없음" : InstalledHead;
    public string BoardFreeText => Facts is { FreeBytes: > 0 } f ? $"{BoardAgent.Mb(f.FreeBytes)} 남음" : "";

    // ---------------------------------------------------------------- ③ confirm

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfirmTitle), nameof(ConfirmIsPython), nameof(ConfirmKind), nameof(ConfirmSource), nameof(DownloadText),
        nameof(WithText), nameof(OnBoardText), nameof(ShowsOnBoard), nameof(FitText), nameof(FitOk), nameof(WhereText), nameof(RegisterText),
        nameof(HasDevelopment), nameof(DevelopmentText), nameof(StepsTitle), nameof(IsBuild), nameof(ShowsBuildLog), nameof(ChipText), nameof(FailedChipText))]
    private LibraryCandidate? _candidate;

    [ObservableProperty] private bool _wantsDevelopment = true;

    public string ConfirmTitle => Candidate is { } c ? $"{c.Name} {c.Version}".TrimEnd() : "";
    public bool ConfirmIsPython => Candidate?.IsPython == true;
    public string ConfirmKind => ConfirmIsPython ? "파이썬" : "C/C++";
    public string ConfirmSource => Candidate?.Build is { } b ? $"직접 빌드 · {b.Path}" : ConfirmIsPython ? "PyPI" : "Ubuntu 22.04";
    public string StepsTitle => ConfirmTitle;
    /// <summary>⑤: the library is compiled from the user's source, not fetched.</summary>
    public bool IsBuild => Candidate?.IsBuild == true;
    public bool ShowsBuildLog => IsBuild && (IsInstalling || IsFailed) && BuildLog2.Length > 0;

    public string DownloadText => Candidate switch
    {
        { Package: { } p } => $"{p.FileName} · {Size(p.Size)}",
        { Python: { WheelFile: { } w } py } => $"{w} · {Size(py.WheelBytes)}",
        _ => "",
    };

    public string WithText
    {
        get
        {
            if (Candidate is { Closure: { } closure })
            {
                var with = closure.Install.Skip(1).Select(p => $"{p.Name} {DebVersion.Upstream(p.Version)} · {Size(p.Size)}").ToList();
                return with.Count == 0 ? "없음" : string.Join(", ", with) + " (보드에 없어요)";
            }
            if (Candidate is { Python: { } py })
                return py.Requires.Count == 0 ? "없음" : string.Join(", ", py.Requires.Take(4)) + " (PyPI에서 같이 받아요)";
            return "";
        }
    }

    public bool ShowsOnBoard => Candidate is { Closure.OnBoard.Count: > 0 };
    public string OnBoardText => Candidate is { Closure: { } closure } ? string.Join(" · ", closure.OnBoard.Select(p => p.Name)) : "";
    public string FitText => Candidate?.Fit.Summary ?? "";
    public bool FitOk => Candidate?.Fit.Fits == true;
    public string WhereText => Candidate is { } c ? $"{BoardLibraryInstaller.Root}/{c.Id}" : "";
    public string RegisterText => ConfirmIsPython ? "자동 · 앱의 파이썬 3.12에 연결" : $"자동 · {BoardLibraryInstaller.LdConf}";
    public bool HasDevelopment => Candidate?.Development is not null;
    public string DevelopmentText => Candidate?.Development is { } dev
        ? $"이 PC에도 개발 파일(헤더) 받기 — 내 프로그램을 보드용으로 빌드할 때 써요 · {dev.Name} {Size(dev.Size)}" : "";

    // ---------------------------------------------------------------- ④ nothing prebuilt: compile it?

    /// <summary>The source folder the user picked (null until then).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSource), nameof(SourcePathText), nameof(SourceKindText), nameof(SourceOk), nameof(SourceProblem), nameof(ShowsSourceProblem),
        nameof(SourceChipKind), nameof(PickSourceLabel))]
    [NotifyCanExecuteChangedFor(nameof(StartBuildCommand))]
    private SourceFolder? _source;

    public bool HasSource => Source is not null;
    public ChipKind SourceChipKind => SourceOk ? ChipKind.Ok : ChipKind.Warn;
    public string PickSourceLabel => HasSource ? "바꾸기" : "폴더 고르기";
    public string SourcePathText => Source?.Path ?? "";
    public string SourceKindText => Source?.KindText ?? "";
    public bool SourceOk => Source?.CanBuild == true;
    public string SourceProblem => Source?.Problem ?? "";
    public bool ShowsSourceProblem => SourceProblem.Length > 0;

    /// <summary>The banner's second line: why ④ shows (nothing found, or the user asked to compile instead).</summary>
    [ObservableProperty] private string _missingText = "";
    /// <summary>④ reached by the user's choice from ② (an info banner), not because nothing was found (a warning).</summary>
    [ObservableProperty] private bool _missingByChoice;

    private ComponentInstaller? Components =>
        _components ??= ComponentCatalog.Find() is { } catalog && _services.ComponentsLocation is { } root
            ? new ComponentInstaller(catalog, root, appVersion: AppServices.AppVersion) : null;

    private ComponentSpec? BuildSpec => Components?.Catalog.Components.FirstOrDefault(c => c.Id == ComponentCatalog.BoardBuild);

    /// <summary>The compile tools are not installed yet: ④ lists what the first compile brings.</summary>
    public bool NeedsBuildTools => _needsToolsForCapture ?? (Components is not { } c || c.StateOf(ComponentCatalog.BoardBuild) != ComponentState.Installed);
    private bool? _needsToolsForCapture;

    /// <summary>"C++ 컴파일러 부분 — 받아 둔 툴체인 압축 파일에서 더 풀어요 (없으면 337 MB 받기)".</summary>
    public string CxxPartText
    {
        get
        {
            if (BuildSpec is not { } spec || Components is not { } c)
                return "C++ 컴파일러 부분";
            var toolchain = spec.Download("toolchain");
            var kept = File.Exists(Path.Combine(c.DownloadsDirectory, toolchain.FileName));
            return kept ? "C++ 컴파일러 부분 — 받아 둔 툴체인 압축 파일에서 더 풀어요"
                : $"C++ 컴파일러 부분 — 받아 둔 툴체인 압축 파일에서 더 풀어요 (없으면 {ComponentSteps.Size(toolchain.Bytes)} 받기)";
        }
    }

    /// <summary>What the toolchain part takes on the PC: "약 310 MB" when the board tools' files are shared, all of it otherwise.</summary>
    public string CxxPartSize
    {
        get
        {
            if (BuildSpec is not { } spec || Components is not { } c)
                return "";
            // cmake.exe with its modules and ninja.exe: the rest of the component is the toolchain
            const long cmakeAndNinja = 26L << 20;
            var shared = c.IsCurrent(ComponentCatalog.BoardTools) ? c.Catalog.Get(ComponentCatalog.BoardTools).InstalledBytes : 0;
            var tens = (long)Math.Round(Math.Max(0, spec.InstalledBytes - cmakeAndNinja - shared) / (double)(10L << 20));
            return "약 " + ComponentSteps.Size(tens * (10L << 20));
        }
    }

    /// <summary>"받기 약 54 MB", or "받아 둔 파일 사용" when both zips are kept from an earlier install.</summary>
    public string BuildToolsDownloadText
    {
        get
        {
            if (BuildSpec is not { } spec || Components is not { } c)
                return "";
            var missing = spec.Downloads.Where(d => d.Id is "cmake" or "ninja" && !File.Exists(Path.Combine(c.DownloadsDirectory, d.FileName))).ToList();
            return missing.Count == 0 ? "받아 둔 파일 사용" : "받기 약 " + ComponentSteps.Size(missing.Sum(d => d.Bytes));
        }
    }

    private bool CanStartBuild() => Source?.CanBuild == true && State is LibraryCardState.Missing or LibraryCardState.Failed;

    // ---------------------------------------------------------------- ⑤ compiling

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsBuildLog))]
    private string _buildLog1 = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsBuildLog))]
    private string _buildLog2 = "";
    /// <summary>"컴파일 중 62%" (Ninja's counts) while compiling; the other phases say what they do.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChipText))]
    private string _buildPhase = "";
    private string? _buildLogFile;

    // ---------------------------------------------------------------- reading the board

    public Task Ready { get; private set; } = Task.CompletedTask;

    public Task RefreshAsync() => State is LibraryCardState.Installing or LibraryCardState.Confirm or LibraryCardState.Searching
        ? Task.CompletedTask : Ready = ReadAsync();

    private BoardLibraryInstaller? InstallerFor(SshClient ssh)
    {
        if (_installer?.Ssh != ssh)
            _installer = new BoardLibraryInstaller(ssh);
        return _installer;
    }

    private async Task ReadAsync(bool keepState = false)
    {
        if (!Board.IsConnected || Board.Ssh is not { } ssh)
            return;
        if (!keepState)
            State = LibraryCardState.Loading;
        try
        {
            Facts = await InstallerFor(ssh)!.ReadAsync();
            ShowInstalled(Facts);
            Problem = "";
        }
        catch (BoardException ex)
        {
            Problem = $"{ex.Message}. 보드가 켜져 있고 연결돼 있는지 확인해 주세요.";
            _shell.PostLog("보드 라이브러리: " + ex.Message + (ex.Detail is { Length: > 0 } d ? " · " + d.Trim() : ""));
        }
        if (!keepState)
            State = LibraryCardState.Idle;
    }

    private void ShowInstalled(BoardLibraryFacts facts)
    {
        Installed.Clear();
        foreach (var info in facts.Installed.OrderBy(i => i.IsPython).ThenBy(i => i.Title, StringComparer.Ordinal))
            Installed.Add(new InstalledLibraryRow(info, info.IsPython ? null : BuildFlagsOf(info.Id), info.Source == "build" ? BuildSourceOf(info.Id) : null));
        OnPropertyChanged(nameof(HasInstalled));
        OnPropertyChanged(nameof(HasSysroot));
        OnPropertyChanged(nameof(InstalledHead));
        OnPropertyChanged(nameof(PutText));
    }

    // ---------------------------------------------------------------- finding

    private string LibrariesFolder => Path.Combine(_services.Workspace.DownloadsDir, "board-libs");
    private string IndexFolder => Path.Combine(_services.Workspace.DownloadsDir, "ubuntu-jammy-arm64");
    /// <summary>The PC's copy of the board's headers and libraries for building programs (development files).</summary>
    public string SysrootFolder => Path.Combine(_services.Workspace.Root, "board-sysroot");

    private bool CanSearch() => HasQuery && State is not (LibraryCardState.Installing or LibraryCardState.Searching or LibraryCardState.Confirm);

    [RelayCommand(CanExecute = nameof(CanSearch))]
    private async Task SearchAsync()
    {
        var word = Query.Trim();
        if (word.Length < 2)
        {
            Problem = "두 글자 이상 넣어 주세요.";
            return;
        }
        Problem = "";
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        State = LibraryCardState.Searching;
        SearchStep = "찾는 중";
        SearchFraction = -1;
        try
        {
            if (Facts is null && Board.Ssh is { } ssh)
                Facts = await InstallerFor(ssh)!.ReadAsync(ct);
            var facts = Facts ?? new BoardLibraryFacts();
            UbuntuArchive? archive = null;
            string? indexProblem = null;
            try
            {
                archive = await ArchiveAsync(ct);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException && !ct.IsCancellationRequested)
            {
                indexProblem = e.Message;
                s_archive = null;
                _shell.PostLog("보드 라이브러리: Ubuntu 패키지 목록을 받지 못했어요 · " + e.Message);
            }
            SearchStep = "PyPI에 묻는 중";
            SearchFraction = -1;
            var c = archive is null ? [] : BoardLibraryFinder.FindC(archive, word, facts);
            var python = await BoardLibraryFinder.FindPythonAsync(Http, archive, word, ct);
            // the best C/C++ matches first, then Python, then the rest (mockup ②)
            var rows = c.Take(2).Concat(python).Concat(c.Skip(2)).Select(x => new LibraryResultRow(x, facts)).ToList();
            Results.Clear();
            foreach (var row in rows)
                Results.Add(row);
            if (rows.Count == 0)
            {
                if (indexProblem is not null)
                {
                    ErrorTitle = "Ubuntu 패키지 목록을 받지 못했어요.";
                    ErrorHelp = "인터넷 연결을 확인하고 다시 찾아 주세요.";
                    Candidate = null;
                    Steps.Clear();
                    State = LibraryCardState.Failed;
                    return;
                }
                ShowMissing(word, byChoice: false);
                return;
            }
            var sources = new List<string>();
            if (c.Count > 0)
                sources.Add("Ubuntu 22.04 arm64 공식 패키지");
            if (python.Count > 0)
                sources.Add("PyPI");
            ResultsHead = $"찾은 것 {rows.Count}개 · {string.Join(" · ", sources)}" + (indexProblem is null ? "" : " (Ubuntu 목록은 받지 못했어요)");
            State = LibraryCardState.Results;
        }
        catch (OperationCanceledException)
        {
            State = LibraryCardState.Idle;
        }
        catch (BoardException ex)
        {
            Problem = $"{ex.Message}. 보드가 켜져 있고 연결돼 있는지 확인해 주세요.";
            State = LibraryCardState.Idle;
        }
    }

    /// <summary>The Ubuntu index, fetched the first time (and when older than three days), read once per run of the app.</summary>
    private async Task<UbuntuArchive> ArchiveAsync(CancellationToken ct)
    {
        if (s_archive is { IsCompletedSuccessfully: true } done && DateTime.UtcNow - s_archiveLoaded < UbuntuArchive.Fresh)
            return done.Result;
        var progress = new Progress<UbuntuProgress>(p =>
        {
            if (p.Step == "index" && p.Total > 0)
            {
                SearchStep = $"Ubuntu 22.04 패키지 목록 받는 중 (처음 한 번) · {BoardAgent.Mb(p.Done)} / {BoardAgent.Mb(p.Total)}";
                SearchFraction = Math.Clamp((double)p.Done / p.Total, 0, 1);
            }
            else if (p.Step == "read")
            {
                SearchStep = "패키지 목록 읽는 중";
                SearchFraction = -1;
            }
        });
        SearchStep = "Ubuntu 22.04 패키지 목록 확인 중";
        s_archive = UbuntuArchive.LoadAsync(IndexFolder, Http, progress, ct: ct);
        var archive = await s_archive;
        s_archiveLoaded = DateTime.UtcNow;
        OnPropertyChanged(nameof(NeedsIndex));
        OnPropertyChanged(nameof(ShowsIndexNote));
        return archive;
    }

    [RelayCommand]
    private void CloseResults()
    {
        Results.Clear();
        State = LibraryCardState.Idle;
    }

    // ---------------------------------------------------------------- ③ put it there

    [RelayCommand]
    private void Put(LibraryResultRow? row)
    {
        if (row is null || !row.CanPut)
            return;
        ErrorTitle = ErrorHelp = "";
        WantsDevelopment = row.Candidate.Development is not null;
        Candidate = row.Candidate;
        State = LibraryCardState.Confirm;
    }

    [RelayCommand]
    private void CancelConfirm() => State = Results.Count > 0 ? LibraryCardState.Results : LibraryCardState.Idle;

    private bool CanStartPut() => Candidate is not null && State is LibraryCardState.Confirm or LibraryCardState.Failed;

    [RelayCommand(CanExecute = nameof(CanStartPut))]
    private async Task StartPutAsync()
    {
        if (Candidate is not { } c || Board.Ssh is not { } ssh || InstallerFor(ssh) is not { } board)
            return;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        PrepareSteps(c);
        Overall = 0;
        ErrorTitle = ErrorHelp = "";
        State = LibraryCardState.Installing;
        var progress = new Progress<(string Step, long Done, long Total)>(OnProgress);
        try
        {
            var facts = Facts ?? await board.ReadAsync(ct);
            BoardLibraryResult result;
            PreparedLibrary prepared;
            if (c.IsPython)
            {
                if (_services.EngineLayout?.PythonExe is not { } python || !File.Exists(python))
                    throw new BoardLibraryException("download", "엔진이 없어서 파이썬 패키지를 받을 수 없어요", "설정 › 구성 요소에서 엔진을 설치해 주세요.");
                prepared = await BoardLibraryFinder.PreparePythonAsync(python, c, LibrariesFolder, progress, ct);
                result = await board.InstallPythonAsync(prepared.Info, prepared.Requirement!, prepared.Archive, progress, ct);
            }
            else
            {
                if (ComponentCatalog.Find() is not { } components)
                    throw new BoardLibraryException("download", "구성 요소 목록을 찾지 못했어요", "TOPST Toolkit을 다시 설치해 주세요.");
                var installer = new ComponentInstaller(components, _services.Workspace.Root, appVersion: AppServices.AppVersion);
                prepared = await BoardLibraryFinder.PrepareCAsync(installer, board, c, facts, LibrariesFolder, progress, ct);
                Mark("fit", StepState.Ok, prepared.Fit.Summary);
                if (prepared.LeftOut.Count > 0)
                    _shell.PostLog($"보드 라이브러리: 보드에 이미 있어서 보내지 않아요 · {string.Join(", ", prepared.LeftOut)}");
                result = await board.InstallAsync(prepared.Info, prepared.Archive, progress, ct);
                if (WantsDevelopment && c.Development is { } dev)
                {
                    OnProgress(("dev", 0, 0));
                    var deb = await BoardLibraryFinder.FetchDebAsync(installer, dev, LibrariesFolder, null, ct);
                    var entries = prepared.Entries.Concat(await BoardLibraryFinder.ReadDebAsync(deb, ct));
                    var names = await Task.Run(() => BoardLibraryFinder.WriteSysroot(entries, SysrootFolder), ct);
                    SaveBuildFlags(c.Id, names);
                    Mark("dev", StepState.Ok, names.Count > 0 ? "-l" + string.Join(" -l", names) : "");
                }
            }
            Finish();
            foreach (var w in result.Warnings)
                _shell.PostLog($"보드 라이브러리: {c.Name} · 참고 · {w}");
            _shell.PostLog($"보드 라이브러리: {c.Name} {c.Version}을(를) 넣었어요 ({BoardLibraryInstaller.Root}/{c.Id}"
                           + (c.IsPython ? ", 앱의 파이썬에 연결)" : $", 경로 등록 {BoardLibraryInstaller.LdConf})"));
            Results.Clear();
            Candidate = null;
            Facts = result.Facts;
            ShowInstalled(result.Facts);
            State = LibraryCardState.Idle;
        }
        catch (OperationCanceledException)
        {
            _shell.PostLog($"보드 라이브러리: {c.Name} 넣기를 멈췄어요. 보드는 그대로예요.");
            State = Results.Count > 0 ? LibraryCardState.Results : LibraryCardState.Idle;
        }
        catch (BoardLibraryException ex)
        {
            MarkFailed(ex.Stage);
            ShowFailure(ex.Message, ex.Help, ex.Detail);
        }
        catch (BoardException ex)
        {
            MarkFailed("upload");
            ShowFailure(ex.Message, "보드가 켜져 있고 연결돼 있는지 확인하고 다시 시도해 주세요.", ex.Detail);
        }
        catch (IOException ex)
        {
            MarkFailed("download");
            ShowFailure("이 PC에서 파일을 다루지 못했어요.", "저장 공간과 작업 폴더를 확인해 주세요.", ex.Message);
        }
    }

    [RelayCommand]
    private void CancelPut() => _cts?.Cancel();

    [RelayCommand]
    private Task RetryAsync() => IsBuild ? StartBuildAsync() : Candidate is null ? SearchAsync() : StartPutAsync();

    [RelayCommand]
    private void CloseError()
    {
        ErrorTitle = ErrorHelp = "";
        // after a build: back to ④ with the folder, to try again once the source is fixed
        State = IsBuild && Source is not null ? LibraryCardState.Missing : Results.Count > 0 ? LibraryCardState.Results : LibraryCardState.Idle;
    }

    // ---------------------------------------------------------------- ④⑤ compile it on this PC

    /// <summary>Where builds happen (<c>&lt;workspace&gt;\board-build\&lt;id&gt;</c>): the build folder stays for the next build of the same source.</summary>
    private string BuildFolder => Path.Combine(_services.Workspace.Root, "board-build");

    /// <summary>④ for a word: nothing prebuilt (a warning), or the user's choice from ② (information).</summary>
    private void ShowMissing(string word, bool byChoice)
    {
        MissingByChoice = byChoice;
        MissingTitle = byChoice ? "소스를 이 PC에서 컴파일해서 넣어요" : $"미리 만든 것을 찾지 못했어요: {word}";
        MissingText = byChoice
            ? "찾은 것이 맞지 않으면, 소스가 있을 때 이 PC에서 보드용으로 컴파일해서 넣을 수 있어요."
            : "Ubuntu 22.04 arm64 패키지와 PyPI에 없어요. 소스가 있으면 이 PC에서 보드용으로 컴파일해서 넣을 수 있어요. 할까요?";
        ErrorTitle = ErrorHelp = "";
        State = LibraryCardState.Missing;
    }

    /// <summary>② "찾는 것이 없나요? 내 소스 폴더로 직접 빌드".</summary>
    [RelayCommand]
    private void CompileInstead()
    {
        ShowMissing(Query.Trim(), byChoice: true);
        MissingTitle = "내 소스 폴더로 직접 빌드해요";
        MissingText = "소스가 있으면 이 PC에서 보드용으로 컴파일해서 넣을 수 있어요.";
    }

    /// <summary>② "소스로 빌드" on a library whose prebuilt files do not fit the board.</summary>
    [RelayCommand]
    private void BuildFromSource(LibraryResultRow? row)
    {
        if (row is null)
            return;
        ShowMissing(row.Candidate.Name, byChoice: true);
        MissingTitle = $"{Korean.Object(row.Candidate.Name)} 소스로 빌드해요";
        MissingText = $"미리 만든 것은 보드와 맞지 않아요({row.Candidate.Fit.Problems.FirstOrDefault() ?? "보드와 맞지 않음"}). "
                      + "소스 폴더가 있으면 이 PC에서 보드용으로 컴파일해서 넣을 수 있어요.";
    }

    [RelayCommand]
    private void CancelMissing() => State = MissingByChoice && Results.Count > 0 ? LibraryCardState.Results : LibraryCardState.Idle;

    [RelayCommand]
    private async Task PickSourceAsync()
    {
        if (_services.Dialogs.PickFolder("라이브러리 소스 폴더 고르기 (CMakeLists.txt가 있는 맨 위 폴더)", Source?.Path) is not { } folder)
            return;
        Source = await Task.Run(() => SourceFolder.Inspect(folder));
    }

    /// <summary>The board folder of a build: the project's name, unless a package the app put there has it.</summary>
    private string BuildIdOf(SourceFolder source)
    {
        var id = BoardLibraryInstaller.IdOf(source.Name, python: false);
        if (id.Length == 0)
            id = "mylib";
        return Facts?.Installed.FirstOrDefault(i => i.Id == id) is { Source: not "build" } ? id + "-build" : id;
    }

    /// <summary>The source folder a library was built from on this PC (<c>source.txt</c> of its build folder), or null.</summary>
    private string? BuildSourceOf(string id)
    {
        try
        {
            var record = Path.Combine(BuildFolder, id, "source.txt");
            return File.Exists(record) ? File.ReadAllText(record).Trim() : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// ⑤: the compile tools the first time (through the components' installer, which asks Windows for rights when the app
    /// is in Program Files), the project set up for the board and compiled, its libraries checked against the board, sent
    /// there with their folder registered, and their headers kept on the PC.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanStartBuild))]
    private async Task StartBuildAsync()
    {
        if (Source is not { } picked || Board.Ssh is not { } ssh || InstallerFor(ssh) is not { } board)
            return;
        if (Components is not { } components)
        {
            Problem = "구성 요소 목록을 찾지 못했어요. TOPST Toolkit을 다시 설치해 주세요.";
            return;
        }
        if (_shell.IsBusy)
        {
            Problem = "다른 작업이 끝난 뒤에 컴파일해 주세요.";
            return;
        }
        Problem = "";
        // looked at again: the user may have changed the folder since picking it
        var source = await Task.Run(() => SourceFolder.Inspect(picked.Path));
        Source = source;
        if (!source.CanBuild)
            return;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var needsTools = NeedsBuildTools;
        var id = BuildIdOf(source);
        Candidate = new LibraryCandidate
        {
            Kind = LibraryKind.C, Name = source.Name, Version = source.Version, Summary = "직접 빌드", Build = source, IdOverride = id,
        };
        PrepareBuildSteps(source, needsTools);
        Overall = 0;
        BuildLog1 = BuildLog2 = "";
        BuildPhase = "";
        ErrorTitle = ErrorHelp = "";
        SetBuildLog(null);
        _failedStage = "";
        State = LibraryCardState.Installing;
        _shell.BeginTask($"{source.Name} 컴파일 중");
        var progress = new Progress<(string Step, long Done, long Total)>(OnProgress);
        IProgress<string> lines = new Progress<string>(OnBuildLine);
        try
        {
            Mark("source", StepState.Ok, "확인됨");
            if (needsTools)
                await InstallBuildToolsAsync(components, ct);
            var tools = new BuildTools(components.FolderOf(ComponentCatalog.BoardBuild));
            var facts = Facts ?? await board.ReadAsync(ct);
            var work = Path.Combine(BuildFolder, id);
            SetBuildLog(Path.Combine(work, "build.log"));
            var sysroot = Directory.Exists(SysrootFolder) ? SysrootFolder : null;
            var output = await Task.Run(() => BoardLibraryBuild.BuildAsync(tools, source, work, sysroot, lines.Report, progress, ct), ct);

            OnProgress(("fit", 0, 0));
            var prepared = await BoardLibraryBuild.PrepareAsync(board, output, source, id, facts, Path.Combine(work, "board"), ct);
            Mark("fit", StepState.Ok, prepared.Fit.Summary);
            if (prepared.LeftOut.Count > 0)
                _shell.PostLog($"보드 라이브러리: 보드에 이미 있어서 보내지 않아요 · {string.Join(", ", prepared.LeftOut)}");
            var result = await board.InstallAsync(prepared.Info, prepared.Archive, progress, ct);
            // the headers and libraries for the user's own programs and the next builds on the PC
            var names = await Task.Run(() => BoardLibraryBuild.WriteSysroot(output.Stage, SysrootFolder), ct);
            SaveBuildFlags(id, names);

            Finish();
            foreach (var w in result.Warnings)
                _shell.PostLog($"보드 라이브러리: {source.Name} · 참고 · {w}");
            _shell.PostLog($"보드 라이브러리: {source.Name}을(를) 컴파일해서 넣었어요 ({BoardLibraryInstaller.Root}/{id}, 경로 등록 {BoardLibraryInstaller.LdConf}, "
                           + $"컴파일 {output.Elapsed.TotalSeconds:0}초)");
            _shell.EndTask("보드에 넣었어요", source.Name);
            Results.Clear();
            Candidate = null;
            Facts = result.Facts;
            ShowInstalled(result.Facts);
            State = LibraryCardState.Idle;
        }
        catch (OperationCanceledException)
        {
            _shell.PostLog($"보드 라이브러리: {source.Name} 컴파일을 멈췄어요. 보드는 그대로예요.");
            _shell.EndTask("취소했어요", source.Name, StepState.Todo);
            State = LibraryCardState.Missing;
        }
        catch (BoardLibraryException ex)
        {
            _failedStage = ex.Stage;
            MarkFailed(ex.Stage);
            // a compile's output is in the log already, line by line
            ShowFailure(ex.Message, ex.Help, ex.Stage is "configure" or "compile" ? null : ex.Detail);
            _shell.EndTask(ex.Message.TrimEnd('.'), source.Name, StepState.Bad);
        }
        catch (BoardException ex)
        {
            _failedStage = "upload";
            MarkFailed("upload");
            ShowFailure(ex.Message, "보드가 켜져 있고 연결돼 있는지 확인하고 다시 시도해 주세요.", ex.Detail);
            _shell.EndTask("보드에 넣지 못했어요", source.Name, StepState.Bad);
        }
        catch (IOException ex)
        {
            _failedStage = "compile";
            MarkFailed("compile");
            ShowFailure("이 PC에서 파일을 다루지 못했어요.", "저장 공간과 작업 폴더를 확인해 주세요.", ex.Message);
            _shell.EndTask("컴파일하지 못했어요", source.Name, StepState.Bad);
        }
        OnPropertyChanged(nameof(FailedChipText));
    }

    /// <summary>The compile tools, the first time: the components' installer (Windows asks for rights when the app is in Program Files).</summary>
    private async Task InstallBuildToolsAsync(ComponentInstaller components, CancellationToken ct)
    {
        OnProgress(("tools", 0, 0));
        var bytes = new Dictionary<string, (long Done, long Total)>(StringComparer.Ordinal);
        var row = Steps.First(s => s.Key == "tools");
        var results = await ComponentRuns.InstallAsync(components, [ComponentCatalog.BoardBuild], _ => { }, new Progress<ComponentProgress>(p =>
        {
            if (p.IsDownload && p.Total is > 0 && p.Done is { } done)
            {
                bytes[p.Key] = (done, p.Total.Value);
                var (sum, total) = (bytes.Values.Sum(b => b.Done), bytes.Values.Sum(b => b.Total));
                row.Fraction = total > 0 ? Math.Clamp((double)sum / total, 0, 1) : -1;
                row.Right = $"{Size(sum)} / {Size(total)}";
                BuildPhase = $"도구 받는 중 {row.Fraction * 100:0}%";
            }
            else if (!p.IsDownload)
            {
                row.Fraction = -1;
                row.Detail = p.Step;
                BuildPhase = "도구 준비 중";
            }
        }), ct);
        _shell.Components.RefreshStates();
        if (results is null)
            throw new BoardLibraryException("tools", "컴파일 도구를 설치하지 않았어요",
                "TOPST Toolkit이 프로그램 폴더에 설치되어 있어 관리자 권한이 있어야 해요. 다시 하면 Windows가 다시 물어봐요.");
        var installed = results.FirstOrDefault();
        if (installed is null || installed.Cancelled)
            throw new OperationCanceledException(ct);
        if (!installed.Success)
            throw new BoardLibraryException("tools", "컴파일 도구를 설치하지 못했어요", "인터넷 연결과 저장 공간을 확인하고 다시 해 주세요.", installed.Error);
        var received = bytes.Values.Sum(b => b.Total);
        row.Detail = "처음 한 번만";
        Mark("tools", StepState.Ok, received > 0 ? $"{Size(received)} 받음" : "준비됨");
        OnPropertyChanged(nameof(NeedsBuildTools));
    }

    private void PrepareBuildSteps(SourceFolder source, bool needsTools)
    {
        Steps.Clear();
        Steps.Add(new UtilityStepRow("source", "소스 확인", source.Summary));
        if (needsTools)
            Steps.Add(new UtilityStepRow("tools", "C++ 컴파일러 · CMake · Ninja 준비", "처음 한 번만"));
        Steps.Add(new UtilityStepRow("configure", "보드용으로 설정", "보드의 라이브러리에 맞춘 설정을 앱이 만들어요"));
        Steps.Add(new UtilityStepRow("compile", "컴파일"));
        Steps.Add(new UtilityStepRow("fit", "보드와 맞는지 확인", "파일이 요구하는 버전을 보드의 라이브러리와 비교해요"));
        Steps.Add(new UtilityStepRow("board", "보드로 보내고 열어 보기", $"{BoardLibraryInstaller.Root}/… · 경로 등록"));
    }

    /// <summary>A line of the build's output: into the log drawer, and the last two under the steps (mockup ⑤).</summary>
    private void OnBuildLine(string line)
    {
        if (line.Trim().Length == 0)
            return;
        _shell.PostLog(line);
        BuildLog1 = BuildLog2;
        BuildLog2 = line;
    }

    [RelayCommand]
    private async Task RebuildAsync(InstalledLibraryRow? row)
    {
        if (row?.BuildSource is not { } path || State is LibraryCardState.Installing)
            return;
        Source = await Task.Run(() => SourceFolder.Inspect(path));
        if (NeedsBuildTools || !Source.CanBuild)
        {
            // the tools to fetch first, or a folder that moved: ④ says so
            ShowMissing(row.Info.Title, byChoice: true);
            MissingTitle = $"{row.Info.Title} 다시 빌드";
            MissingText = Source.CanBuild ? "같은 소스로 다시 컴파일해서 보드의 것을 바꿔요." : "소스 폴더를 다시 골라 주세요.";
            return;
        }
        State = LibraryCardState.Missing;
        await StartBuildAsync();
    }

    public bool HasBuildLog => _buildLogFile is not null && File.Exists(_buildLogFile);

    private void SetBuildLog(string? file)
    {
        _buildLogFile = file;
        OnPropertyChanged(nameof(HasBuildLog));
    }

    [RelayCommand]
    private void OpenBuildLog()
    {
        if (HasBuildLog)
            _services.Dialogs.OpenWithShell(_buildLogFile!);
    }

    private string _failedStage = "";

    /// <summary>The red chip after a failure: what did not happen.</summary>
    public string FailedChipText => IsBuild && _failedStage is "tools" or "configure" or "compile" ? "컴파일 못함" : "넣지 못함";

    private void ShowFailure(string title, string help, string? detail)
    {
        ErrorTitle = title.TrimEnd('.') + ".";
        ErrorHelp = help;
        State = LibraryCardState.Failed;
        _shell.PostLog($"보드 라이브러리: {title}{(string.IsNullOrWhiteSpace(detail) ? "" : " · " + detail.Trim().Replace('\n', ' '))}");
    }

    private void PrepareSteps(LibraryCandidate c)
    {
        Steps.Clear();
        if (c.IsPython)
        {
            Steps.Add(new UtilityStepRow("download", "받기", "PyPI에서 보드용 휠과 필요한 패키지"));
            Steps.Add(new UtilityStepRow("upload", "보드로 보내기"));
            Steps.Add(new UtilityStepRow("unpack", "앱의 파이썬에 넣기", "앱 전용 폴더에만 넣어요"));
            Steps.Add(new UtilityStepRow("check", "불러와 보기", "보드의 파이썬으로 import 해 봐요"));
            Steps.Add(new UtilityStepRow("register", "앱의 파이썬에 연결"));
            return;
        }
        var count = c.Closure?.Install.Count ?? 1;
        Steps.Add(new UtilityStepRow("download", "받기", $"Ubuntu 22.04 공식 패키지 {count}개"));
        Steps.Add(new UtilityStepRow("fit", "보드와 맞는지 확인", "파일이 요구하는 버전을 보드의 라이브러리와 비교해요"));
        Steps.Add(new UtilityStepRow("upload", "보드로 보내기"));
        Steps.Add(new UtilityStepRow("unpack", "보드에 풀기", "앱 전용 폴더에만 풀어요"));
        Steps.Add(new UtilityStepRow("check", "보드에서 열어 보기", "보드의 로더로 라이브러리를 하나씩 열어 봐요"));
        Steps.Add(new UtilityStepRow("register", "경로 등록", BoardLibraryInstaller.LdConf));
        if (WantsDevelopment && c.Development is { } dev)
            Steps.Add(new UtilityStepRow("dev", "이 PC에 개발 파일 받기", dev.Name));
    }

    private static readonly Dictionary<string, (double Start, double Share)> Shares = new()
    {
        ["download"] = (0, 0.3), ["fit"] = (0.3, 0.1), ["upload"] = (0.4, 0.25), ["unpack"] = (0.65, 0.1), ["check"] = (0.75, 0.1),
        ["register"] = (0.85, 0.1), ["dev"] = (0.95, 0.05),
    };

    /// <summary>A build shows the board's four stages as one line (mockup ⑤ "보드로 보내고 열어 보기").</summary>
    private string StepKey(string key) => IsBuild && key is "upload" or "unpack" or "check" or "register" ? "board" : key;

    private void OnProgress((string Step, long Done, long Total) p)
    {
        var key = StepKey(p.Step);
        var index = Steps.ToList().FindIndex(s => s.Key == key);
        if (index < 0)
            return;
        if (IsBuild)
        {
            OnBuildProgress(index, key, p.Done, p.Total);
            return;
        }
        for (var i = 0; i < index; i++)
            if (Steps[i].State != StepState.Ok)
            {
                Steps[i].State = StepState.Ok;
                Steps[i].Fraction = -1;
            }
        var step = Steps[index];
        step.State = StepState.Running;
        var fraction = p.Total > 0 ? Math.Clamp((double)p.Done / p.Total, 0, 1) : 0;
        if (p.Step is "download" or "upload" && p.Total > 0)
        {
            step.Fraction = fraction;
            step.Right = $"{Size(p.Done)} / {Size(p.Total)}";
            if (fraction >= 1)
            {
                step.Fraction = -1;
                step.Right = p.Step == "download" ? $"{Size(p.Total)} · 확인됨" : Size(p.Total);
            }
        }
        if (Shares.TryGetValue(p.Step, out var share))
            Overall = Math.Max(Overall, share.Start + share.Share * (p.Step is "download" or "upload" ? fraction : 0));
        OnPropertyChanged(nameof(ChipText));
    }

    /// <summary>⑤: the earlier lines done, this one running; the compile line with Ninja's counts and a bar.</summary>
    private void OnBuildProgress(int index, string key, long done, long total)
    {
        for (var i = 0; i < index; i++)
            if (Steps[i].State != StepState.Ok)
            {
                Steps[i].State = StepState.Ok;
                Steps[i].Fraction = -1;
            }
        var step = Steps[index];
        step.State = StepState.Running;
        switch (key)
        {
            case "configure":
                BuildPhase = "설정 중";
                break;
            case "compile" when total > 0:
                var fraction = Math.Clamp((double)done / total, 0, 1);
                step.Fraction = fraction;
                step.Right = $"{done} / {total}";
                BuildPhase = $"컴파일 중 {fraction * 100:0}%";
                _shell.TaskDetail = $"{done} / {total}";
                _shell.TaskProgress = fraction;
                break;
            case "compile":
                BuildPhase = "컴파일 중";
                break;
            case "fit" or "board":
                if (index > 0 && Steps[index - 1].Key == "compile")
                {
                    Steps[index - 1].Fraction = -1;
                    // no counts came: Ninja had nothing to do ([다시 빌드] with the source unchanged)
                    if (string.IsNullOrEmpty(Steps[index - 1].Right))
                        Steps[index - 1].Right = "바뀐 것 없음";
                }
                BuildPhase = "보드에 넣는 중";
                _shell.TaskTitle = $"{Candidate?.Name} 보드에 넣는 중";
                _shell.TaskDetail = "";
                break;
        }
    }

    private void Mark(string key, StepState state, string right)
    {
        foreach (var s in Steps)
            if (s.Key == key)
            {
                s.State = state;
                s.Fraction = -1;
                if (right.Length > 0)
                    s.Right = right;
            }
    }

    private void Finish()
    {
        foreach (var s in Steps)
        {
            s.State = StepState.Ok;
            s.Fraction = -1;
        }
        Overall = 1;
    }

    private void MarkFailed(string stage)
    {
        var key = StepKey(stage switch { "remove" => "register", _ => stage });
        var row = Steps.FirstOrDefault(s => s.Key == key) ?? Steps.FirstOrDefault(s => s.State == StepState.Running);
        if (row is null)
            return;
        row.State = StepState.Bad;
        row.Fraction = -1;
    }

    public string ChipText => IsBuild ? (BuildPhase.Length > 0 ? BuildPhase : "컴파일 준비 중") : $"넣는 중 {Overall * 100:0}%";
    partial void OnOverallChanged(double value) => OnPropertyChanged(nameof(ChipText));

    // ---------------------------------------------------------------- ⑥ installed

    [RelayCommand]
    private async Task RemoveAsync(InstalledLibraryRow? row)
    {
        if (row is null || Board.Ssh is not { } ssh || InstallerFor(ssh) is not { } board)
            return;
        var what = row.IsPython
            ? "앱의 파이썬에 연결한 것도 같이 지워요."
            : "폴더와 등록한 라이브러리 경로를 같이 지워요. 이 라이브러리를 쓰는 프로그램은 더 돌지 않아요.";
        if (!_services.Dialogs.Confirm($"보드에서 {row.Info.Title}을(를) 지울까요?", what, "지우기", danger: true))
            return;
        row.IsBusy = true;
        try
        {
            Facts = await board.RemoveAsync(row.Info.Id);
            ShowInstalled(Facts);
            _shell.PostLog($"보드 라이브러리: {row.Info.Title}을(를) 지웠어요");
            // the status bar still saying this library went onto the board ("보드에 넣었어요 · mylib") is wrong now
            if (!_shell.IsBusy && _shell.TaskDetail == row.Info.Title)
                _shell.EndTask("준비됨");
        }
        catch (BoardLibraryException ex)
        {
            ShowFailure(ex.Message, ex.Help, ex.Detail);
        }
        catch (BoardException ex)
        {
            ShowFailure(ex.Message, "보드가 켜져 있고 연결돼 있는지 확인해 주세요.", ex.Detail);
        }
        finally
        {
            row.IsBusy = false;
        }
    }

    /// <summary>The Python packages the app put on the board: they go with the app's Python.</summary>
    public IReadOnlyList<BoardLibraryInfo> PythonPackages => Facts?.Installed.Where(i => i.IsPython).ToList() ?? [];

    /// <summary>Takes the Python packages off the board after the app's Python went (their <c>.pth</c> files went with it).</summary>
    internal async Task RemovePythonPackagesAsync()
    {
        if (Board.Ssh is not { } ssh || InstallerFor(ssh) is not { } board)
            return;
        foreach (var info in PythonPackages)
        {
            try
            {
                Facts = await board.RemoveAsync(info.Id);
                _shell.PostLog($"보드 라이브러리: {info.Title}을(를) 지웠어요 (앱의 파이썬과 같이)");
            }
            catch (Exception e) when (e is BoardLibraryException or BoardException)
            {
                _shell.PostLog($"보드 라이브러리: {info.Title}을(를) 지우지 못했어요 · {e.Message}");
            }
        }
        if (Facts is not null)
            ShowInstalled(Facts);
    }

    [RelayCommand]
    private void CopyFlags(InstalledLibraryRow? row)
    {
        if (row is not { HasBuildFlags: true })
            return;
        try
        {
            System.Windows.Clipboard.SetText(row.BuildFlags);
            _shell.PostLog("빌드 옵션을 복사했어요: " + row.BuildFlags);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // another program holds the clipboard; trying again works
        }
    }

    [RelayCommand]
    private void OpenSysroot()
    {
        if (Directory.Exists(SysrootFolder))
            _services.Dialogs.ShowInExplorer(SysrootFolder);
    }

    [RelayCommand]
    private void OpenLicense()
    {
        if (Candidate?.LicenseUrl is { Length: > 0 } url)
            _services.Dialogs.OpenUrl(url);
    }

    // ---------------------------------------------------------------- the PC's development files

    private string FlagsFile(string id) => Path.Combine(SysrootFolder, ".topst", id + ".txt");

    private void SaveBuildFlags(string id, IReadOnlyList<string> names)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FlagsFile(id))!);
        File.WriteAllLines(FlagsFile(id), names);
    }

    /// <summary>
    /// <c>-I… -L… -Wl,-rpath-link,… -lmosquitto</c> for a library whose development files are on the PC (the linker
    /// needs the folder of what the library itself needs too); null when this PC has none for it.
    /// </summary>
    private string? BuildFlagsOf(string id)
    {
        try
        {
            if (!File.Exists(FlagsFile(id)))
                return null;
            var names = File.ReadAllLines(FlagsFile(id)).Where(n => n.Length > 0).ToList();
            // Ubuntu's packages keep their libraries in the multiarch folder, what the app built in usr/lib
            var dirs = BoardLibraryBuild.BoardLibDirs(SysrootFolder).ToList();
            var lib = dirs.FirstOrDefault(d => names.Any(n => File.Exists(Path.Combine(d, $"lib{n}.so")))) ?? dirs[0];
            var flags = $"-I\"{Path.Combine(SysrootFolder, "usr", "include")}\" -L\"{lib}\" -Wl,-rpath-link,\"{lib}\"";
            return names.Count == 0 ? flags : flags + " " + string.Join(' ', names.Select(n => "-l" + n));
        }
        catch (IOException)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- words

    /// <summary>"61 KB", "1.4 MB", "2.1 GB".</summary>
    public static string Size(long bytes) => bytes < 1L << 20
        ? $"{Math.Max(1, (bytes + 512) / 1024)} KB"
        : BoardAgent.Mb(bytes);

    public static string Short(string text, int max)
    {
        var line = text.Trim();
        return line.Length <= max ? line : line[..(max - 1)].TrimEnd() + "…";
    }

    // ---------------------------------------------------------------- screen captures

    /// <summary>For the screen capture (design checks): a state of the card with made-up answers, no board and no network.</summary>
    internal void ShowForCapture(LibraryCardState state, BoardLibraryFacts facts, string query = "", IEnumerable<LibraryCandidate>? results = null,
        LibraryCandidate? candidate = null, string error = "", string help = "", IReadOnlyDictionary<string, string>? flags = null,
        Action<BoardLibrariesViewModel>? steps = null, SourceFolder? source = null, bool? needsTools = null,
        IReadOnlyDictionary<string, string>? buildSources = null, string failedStage = "")
    {
        Facts = facts;
        Installed.Clear();
        foreach (var info in facts.Installed)
            Installed.Add(new InstalledLibraryRow(info, flags?.GetValueOrDefault(info.Id), buildSources?.GetValueOrDefault(info.Id)));
        OnPropertyChanged(nameof(HasInstalled));
        OnPropertyChanged(nameof(HasSysroot));
        OnPropertyChanged(nameof(InstalledHead));
        OnPropertyChanged(nameof(PutText));
        Query = query;
        Results.Clear();
        foreach (var c in results ?? [])
            Results.Add(new LibraryResultRow(c, facts));
        ResultsHead = $"찾은 것 {Results.Count}개 · Ubuntu 22.04 arm64 공식 패키지 · PyPI";
        MissingByChoice = false;
        MissingTitle = $"미리 만든 것을 찾지 못했어요: {query}";
        MissingText = "Ubuntu 22.04 arm64 패키지와 PyPI에 없어요. 소스가 있으면 이 PC에서 보드용으로 컴파일해서 넣을 수 있어요. 할까요?";
        Source = source;
        _needsToolsForCapture = needsTools;
        OnPropertyChanged(nameof(NeedsBuildTools));
        Candidate = candidate;
        ErrorTitle = error;
        ErrorHelp = help;
        _failedStage = failedStage;
        BuildLog1 = BuildLog2 = BuildPhase = "";
        if (candidate is not null && state is LibraryCardState.Installing or LibraryCardState.Failed)
        {
            if (candidate.Build is { } build)
                PrepareBuildSteps(build, needsTools == true);
            else
                PrepareSteps(candidate);
            Overall = 0;
            steps?.Invoke(this);
        }
        State = state;
        OnPropertyChanged(nameof(FailedChipText));
    }

    /// <summary>For the screen capture: a line of the build's output under ⑤'s steps.</summary>
    internal void BuildLineForCapture(string line) => OnBuildLine(line);

    /// <summary>For the screen capture: moves the install's lines as the real progress would.</summary>
    internal void ProgressForCapture(string step, long done, long total) => OnProgress((step, done, total));

    internal void MarkForCapture(string step, StepState state, string right) => Mark(step, state, right);
}
