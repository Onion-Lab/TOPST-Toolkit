using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TopstToolkit.App.Controls;
using TopstToolkit.App.Services;
using TopstToolkit.Core.Board;
using TopstToolkit.Core.Components;
using TopstToolkit.Core.Export;

namespace TopstToolkit.App.ViewModels;

/// <summary>
/// 보드 › 유틸리티의 ONNX Runtime · NPU 실행 공급자 (design §11 "ONNX Runtime으로 쓰기", docs/mockups/mockup-onnxruntime.html
/// ③–⑥): the official wheels of ONNX Runtime and numpy and the app's provider package go into the app's Python on the
/// board, so that a program of the customer runs a model exported as "ONNX Runtime용 모델" on the NPU. Where the board
/// has no Python of the app yet, the install puts it there first.
/// </summary>
public partial class BoardOrtViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly ShellViewModel _shell;
    private readonly BoardUtilitiesViewModel _owner;
    private readonly DispatcherTimer _clock;
    private readonly Stopwatch _watch = new();
    private CancellationTokenSource? _cts;
    private TimeSpan? _shownElapsed;
    /// <summary>This install put the app's Python on the board before it stopped: the board is not "as it was".</summary>
    private bool _pythonCameAlong;
    /// <summary>Where each line starts on the bar and how much of it it is.</summary>
    private Dictionary<string, (double Start, double Share)> _shares = [];

    public BoardOrtViewModel(AppServices services, ShellViewModel shell, BoardUtilitiesViewModel owner, string? helpersDir)
    {
        _services = services;
        _shell = shell;
        _owner = owner;
        _clock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) =>
        {
            OnPropertyChanged(nameof(ElapsedText));
            OnPropertyChanged(nameof(HeaderNote));
        }, Dispatcher.CurrentDispatcher);
        _clock.Stop();
        Spec = owner.Catalog?.OnnxRuntime;
        if (Spec is null || helpersDir is null)
            return;
        try
        {
            Package = BoardOrtPackage.Load(helpersDir);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // an app folder without the provider's library: the card says so and offers no install
            Problem = "앱에 NPU 실행 공급자 파일이 없어요. TOPST Toolkit을 다시 설치해 주세요.";
            _shell.PostLog("보드 유틸리티: " + e.Message);
        }
    }

    /// <summary>What the catalog says of it; null in an app whose catalog has none (no pill, no card).</summary>
    public BoardOrtSpec? Spec { get; }
    /// <summary>The provider package the app carries.</summary>
    public BoardOrtPackage? Package { get; }
    public bool IsOffered => Spec is not null;
    private BoardUtilityCatalog? Catalog => _owner.Catalog;
    private BoardUtilitySpec? Python => _owner.Python;
    private BoardConnection Board => _shell.Board;
    private string DownloadFolder => BoardUtilityInstaller.DownloadFolderIn(_services.Workspace.DownloadsDir);

    [ObservableProperty] private string _problem = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChipText), nameof(ChipKind), nameof(Title), nameof(IsNotInstalled), nameof(IsConfirm), nameof(IsInstalling),
        nameof(IsInstalled), nameof(IsFailed), nameof(IsLoading), nameof(IsSelected), nameof(Description), nameof(ShowsDescription), nameof(ShowsMeta),
        nameof(HeaderNote), nameof(ShowsCard), nameof(ShowsNotes), nameof(PillTitle), nameof(PillTip), nameof(PutText), nameof(Meta), nameof(NeedsUpdate),
        nameof(IsUpdate))]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand), nameof(StartInstallCommand), nameof(RemoveCommand))]
    private UtilityCardState _state = UtilityCardState.Loading;

    /// <summary>
    /// What the board has (null until read). Whatever the card learns from the board (read, installed, removed) it tells
    /// the connection as well (<see cref="BoardConnection.SetOrt"/>), also when it is what the card showed already:
    /// 실행 offers "ONNX Runtime" by it and 7 내보내기 says what the board has.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(Meta), nameof(InstalledMeta), nameof(HeaderNote), nameof(PillTitle), nameof(PutText), nameof(FreeText),
        nameof(BoardFreeText), nameof(HasPython), nameof(NeedsText), nameof(SpaceText), nameof(PythonNote), nameof(ShowsPythonNote), nameof(SnippetHelp),
        nameof(DownloadLines), nameof(NeedsUpdate), nameof(IsUpdate), nameof(ChipText), nameof(ChipKind), nameof(StartInstallText), nameof(Description))]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand))]
    private BoardOrtState? _boardState;

    /// <summary>This PC downloaded the wheels before: the install sends them without downloading.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Meta), nameof(DownloadLines))]
    private bool _isDownloaded;

    [ObservableProperty] private string _errorTitle = "";
    [ObservableProperty] private string _errorHelp = "";
    [ObservableProperty] private double _overall;

    /// <summary>The installed card opened from its pill.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsCard), nameof(ShowsNotes), nameof(PillTip))]
    private bool _isOpen;

    public bool IsLoading => State == UtilityCardState.Loading;
    public bool IsNotInstalled => State == UtilityCardState.NotInstalled;
    public bool IsConfirm => State == UtilityCardState.Confirm;
    public bool IsInstalling => State == UtilityCardState.Installing;
    public bool IsInstalled => State == UtilityCardState.Installed;
    public bool IsFailed => State == UtilityCardState.Failed;
    /// <summary>The card stands out (blue edge) while the user is in the middle of something with it.</summary>
    public bool IsSelected => State is UtilityCardState.Confirm or UtilityCardState.Installing or UtilityCardState.Failed;

    /// <summary>The whole card: while it is not there, while the user is in the middle of it, or opened from its pill.</summary>
    public bool ShowsCard => IsOffered && (State is UtilityCardState.NotInstalled or UtilityCardState.Confirm or UtilityCardState.Installing
        or UtilityCardState.Failed || (State == UtilityCardState.Installed && IsOpen));

    /// <summary>The right column's "알아 두면 좋아요": while the user decides, installs or reads how to use it.</summary>
    public bool ShowsNotes => IsOffered && (IsSelected || (IsInstalled && IsOpen));

    public ObservableCollection<UtilityStepRow> Steps { get; } = [];

    // ---------------------------------------------------------------- what the card says

    private const string Name = "ONNX Runtime · NPU 실행 공급자";

    /// <summary>What the card names: the versions the board has, also while [업데이트] is under way (<see cref="IsUpdate"/>).</summary>
    private bool ShowsBoards => IsInstalled || IsUpdate;

    // a no-break space keeps the provider's version with its name when the title wraps in a narrow window
    public string Title => ShowsBoards && BoardState is { Version: { Length: > 0 } v } s
        ? $"ONNX Runtime {v}" + (s.Provider is { Length: > 0 } p ? $" · NPU 실행 공급자\u00A0{p}" : "") : Name;

    public string PillTitle => ShowsBoards && BoardState?.Version is { Length: > 0 } v ? $"ONNX Runtime {v}" : Name;
    public string PillTip => !IsInstalled ? "내 파이썬 프로그램이 ONNX Runtime으로 NPU를 쓰게 설치할 수 있어요"
        : IsOpen ? "ONNX Runtime 칸 접기" : "ONNX Runtime 칸 열기 (쓰는 법, 지우기)";

    public string ChipText => State switch
    {
        UtilityCardState.Loading => "확인 중",
        UtilityCardState.Installing => IsStopping ? "멈추는 중" : $"{(IsUpdate ? "업데이트" : "설치")} 중 {Overall * 100:0}%",
        UtilityCardState.Installed => NeedsUpdate ? "업데이트 필요" : "설치됨",
        UtilityCardState.Failed => IsUpdate ? "업데이트 못 함" : "설치 못 함",
        UtilityCardState.Confirm when IsUpdate => "업데이트 필요",
        _ => "설치 안 됨",
    };

    public ChipKind ChipKind => State switch
    {
        UtilityCardState.Installing => ChipKind.Running,
        UtilityCardState.Installed => NeedsUpdate ? ChipKind.Warn : ChipKind.Ok,
        UtilityCardState.Failed => ChipKind.Bad,
        UtilityCardState.Confirm when IsUpdate => ChipKind.Warn,
        _ => ChipKind.Muted,
    };

    /// <summary>
    /// [업데이트] was pressed (or its install is under way, or failed): the board keeps what it has until the new one
    /// works there (<see cref="BoardOrtInstaller.PlaceScript"/>), so the card goes on naming it.
    /// </summary>
    public bool IsUpdate => BoardState is { Usable: true } && State is UtilityCardState.Confirm or UtilityCardState.Installing or UtilityCardState.Failed;

    /// <summary>
    /// The board has it from an app before provider 0.4.0: a program there has to register the provider itself, which
    /// the lines below (and 7 내보내기's) no longer do. [업데이트] installs it again, the same steps as [설치]; the old
    /// folder stays until the new one works.
    /// </summary>
    public bool NeedsUpdate => IsInstalled && BoardState is { Usable: true, Auto: false };

    /// <summary>The confirm step's button: the board has one already, or not.</summary>
    public string StartInstallText => BoardState is { Usable: true } ? "업데이트 시작" : "설치 시작";

    public string Description => IsConfirm && IsUpdate && Package is { } package
        ? $"새 NPU 실행 공급자({package.Version})를 넣어요. 보드에서 도는지 확인한 뒤에 지금 것과 바꿔요."
        : IsConfirm
        ? "내 파이썬 프로그램이 ONNX Runtime으로 NPU를 쓸 수 있게 해요."
        : "내 파이썬 프로그램이 ONNX Runtime으로 NPU를 쓸 수 있게 해요. 7 내보내기에서 만든 ONNX Runtime용 모델을 돌려요.";

    public bool ShowsDescription => State is UtilityCardState.NotInstalled or UtilityCardState.Confirm or UtilityCardState.Loading;
    public bool ShowsMeta => State == UtilityCardState.NotInstalled;

    /// <summary>The board has the app's Python (what the board said last; the Python card's word until then).</summary>
    public bool HasPython => BoardState?.HasPython ?? _owner.BoardState?.Installed ?? false;

    /// <summary>"받기 36.7 MB · 보드에 약 111 MB · 앱의 파이썬 3.12에 넣어요".</summary>
    public string Meta
    {
        get
        {
            if (Spec is null)
                return "";
            if (BoardState is { Installed: true, Usable: false, HasPython: true })
                return "보드에 파일은 있는데 앱의 파이썬과 연결이 끊겼어요. 다시 설치하면 고쳐져요.";
            var fetch = IsDownloaded ? "이 PC에 받아 둠" : $"받기 {BoardAgent.Mb(Spec.DownloadBytes)}";
            var python = HasPython || Python is null ? $"앱의 {PythonName}에 넣어요" : $"{PythonName}도 같이 설치해요";
            return $"{fetch} · 보드에 약 {BoardAgent.Mb(Spec.InstalledBytes)} · {python}";
        }
    }

    /// <summary>"파이썬 3.12".</summary>
    private string PythonName => Python?.Title ?? "파이썬";

    /// <summary>The wheels, one line each: "ONNX Runtime 1.32.0 공식 배포판 · 22.1 MB".</summary>
    public IReadOnlyList<string> DownloadLines => Spec is null ? [] :
        [.. Spec.Downloads.Select(d => IsDownloaded ? $"{d.Name} · 이 PC에 받아 둠" : $"{d.Name} · {BoardAgent.Mb(d.Bytes)}")];

    /// <summary>"NPU 실행 공급자 0.3.0 · 42 KB".</summary>
    public string PackageText => Package is null ? "" : $"NPU 실행 공급자 {Package.Version} · {Math.Max(1, Package.Bytes / 1024)} KB";

    /// <summary>"파이썬 3.12.16 (설치됨)", or that it comes along.</summary>
    public string NeedsText => Python is null ? "" : HasPython
        ? $"파이썬 {(_owner.BoardState is { Installed: true, Version: { Length: > 0 } v } ? v : Python.Version)} (설치됨)"
        : $"{PythonName} · 같이 설치해요";

    /// <summary>"약 111 MB", with the app's Python where that comes along.</summary>
    public string SpaceText => Spec is null ? "" : $"약 {BoardAgent.Mb(Spec.InstalledBytes + (HasPython ? 0 : Python?.InstalledBytes ?? 0))}";
    public string FreeText => BoardState is { FreeBytes: > 0 } s ? $"({BoardAgent.Mb(s.FreeBytes)} 남음)" : "";
    public string BoardFreeText => BoardState is { FreeBytes: > 0 } s ? $"{BoardAgent.Mb(s.FreeBytes)} 남음" : "";
    public string FolderText => Spec is null || Catalog is null ? "" : Catalog.FolderOf(Spec);

    public bool ShowsPythonNote => !HasPython && Python is not null;
    public string PythonNote => Python is null ? "" : _owner.IsDownloaded
        ? $"보드에 {PythonName}가 없어서 같이 설치해요. 파일은 이 PC에 받아 둔 것을 써요."
        : $"보드에 {PythonName}가 없어서 같이 설치해요. {BoardAgent.Mb(Python.Download.Bytes)}를 더 받아요.";

    /// <summary>The line under the name while installing, once installed, and after a failure.</summary>
    public string HeaderNote => State switch
    {
        UtilityCardState.Installing => IsStopping ? "멈추는 중이에요. 보드에 넣던 것은 지워요." : $"{ElapsedText} · 받은 뒤 SHA-256을 확인해요",
        UtilityCardState.Installed => NeedsUpdate && Package is { } package
            ? $"새 NPU 실행 공급자 {TopstToolkit.Core.Text.Korean.VersionSubject(package.Version)} 있어요. 업데이트하면 내 프로그램에서 공급자를 따로 등록하지 않아도 돼요."
            : InstalledMeta,
        UtilityCardState.Failed => _pythonCameAlong ? $"{PythonName}는 설치됐어요. ONNX Runtime은 넣지 않았어요." : "보드는 그대로예요.",
        _ => "",
    };

    public string InstalledMeta
    {
        get
        {
            if (BoardState is not { Installed: true } s)
                return "";
            var parts = new List<string>();
            if (s.InstalledAt is { } at)
                parts.Add(BoardManageViewModel.When(at, DateTimeOffset.Now));
            if (s.Bytes > 0)
                parts.Add($"약 {BoardAgent.Mb(s.Bytes)}");
            parts.Add(FolderText);
            return string.Join(" · ", parts);
        }
    }

    /// <summary>
    /// The lines a program of the customer needs, as the export screen shows them for its own model: ONNX Runtime's own
    /// functions and the provider's name (the app's Python registers the provider when the program imports onnxruntime).
    /// </summary>
    public string Snippet => OrtExample.Snippet("yolov8n_npu.onnx", "images");

    public string SnippetHelp =>
        $"모델은 7 내보내기에서 ‘ONNX Runtime용 모델’을 골라 만들어요. NPU 실행 공급자는 providers에 이름만 적으면 돼요(설치할 때 ONNX Runtime이 알아서 찾게 해 둬요). NPU 0과 CPU 스레드 1개로 열어요. 프로그램은 {PythonCommand} 내_프로그램.py로 돌려요.";

    /// <summary>
    /// How a program is started with the app's Python: its command (<c>python3</c>, <c>python3.12</c>) where the app made
    /// one, else the program's whole path. A board with commands of those names of its own keeps them, and they start
    /// the board's Python, which has no ONNX Runtime of ours.
    /// </summary>
    private string PythonCommand => _owner.CommandName;

    /// <summary>The right column's ONNX Runtime line.</summary>
    public string PutText => State switch
    {
        UtilityCardState.Loading => "확인 중",
        UtilityCardState.Installing => IsStopping ? "멈추는 중" : IsUpdate ? "바꾸는 중" : "넣는 중",
        UtilityCardState.Installed or UtilityCardState.Confirm or UtilityCardState.Failed when ShowsBoards && BoardState is { } s
            => $"약 {BoardAgent.Mb(s.Bytes > 0 ? s.Bytes : Spec?.InstalledBytes ?? 0)}",
        _ => "없음",
    };

    public string ElapsedText => (_shownElapsed ?? _watch.Elapsed) is var e && (_shownElapsed is not null || _watch.IsRunning || e > TimeSpan.Zero)
        ? $"지난 시간 {(int)e.TotalMinutes:00}:{e.Seconds:00}" : "";

    partial void OnOverallChanged(double value) => OnPropertyChanged(nameof(ChipText));

    /// <summary>The Python card changed (installed, removed, read): what this card says of Python follows.</summary>
    internal void OnPythonChanged()
    {
        OnPropertyChanged(nameof(HasPython));
        OnPropertyChanged(nameof(NeedsText));
        OnPropertyChanged(nameof(SpaceText));
        OnPropertyChanged(nameof(Meta));
        OnPropertyChanged(nameof(PythonNote));
        OnPropertyChanged(nameof(ShowsPythonNote));
        OnPropertyChanged(nameof(SnippetHelp));
        InstallCommand.NotifyCanExecuteChanged();
        StartInstallCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void Toggle() => IsOpen = !IsOpen;

    /// <summary>[실행 탭에서 돌려 보기]: the page shows 보드 › 실행 with 실행 방법 "ONNX Runtime" (mockup ⑥ → ⑦).</summary>
    public event EventHandler? RunRequested;

    [RelayCommand]
    private void TryInRunTab() => RunRequested?.Invoke(this, EventArgs.Empty);

    // ---------------------------------------------------------------- reading the board

    /// <summary>Reads what the board has, when the tab shows (not in the middle of an install).</summary>
    public async Task RefreshAsync()
    {
        if (Spec is null || Catalog is null || State is UtilityCardState.Installing or UtilityCardState.Confirm
            || !Board.IsConnected || Board.Ssh is not { } ssh)
            return;
        State = UtilityCardState.Loading;
        try
        {
            IsDownloaded = await BoardOrtInstaller.DownloadedAsync(Spec, DownloadFolder);
            BoardState = await new BoardOrtInstaller(ssh, Catalog).ReadAsync();
            Board.SetOrt(BoardState);
            State = BoardState.Usable ? UtilityCardState.Installed : UtilityCardState.NotInstalled;
            if (NeedsUpdate)
                IsOpen = true;      // the card with its [업데이트], not only the pill
        }
        catch (BoardException ex)
        {
            // only the reading failed: the card stays usable (the Python card says why above it)
            _shell.PostLog("보드 유틸리티: " + ex.Message + (ex.Detail is { Length: > 0 } d ? " · " + d.Trim() : ""));
            State = UtilityCardState.NotInstalled;
        }
    }

    /// <summary>For the screen capture (design checks): a state of the card without a board.</summary>
    internal void ShowForCapture(UtilityCardState state, BoardOrtState? board, bool downloaded = false, string error = "", string help = "",
        double upload = 0.58, TimeSpan? elapsed = null, bool open = false)
    {
        BoardState = board;
        IsDownloaded = downloaded;
        ErrorTitle = error;
        ErrorHelp = help;
        _shownElapsed = elapsed;
        IsOpen = open;
        if (state is UtilityCardState.Installing or UtilityCardState.Failed && Spec is not null)
        {
            var withPython = !HasPython;
            PrepareSteps(withPython);
            Overall = 0;
            var python = withPython ? Python?.Download.Bytes ?? 0 : 0;
            var total = python + Spec!.DownloadBytes;
            OnDownload(total, total);
            MarkDownloaded(downloaded, total);
            if (withPython)
                Advance("python", 0, 0, "도는지 확인했어요");
            var sending = Spec.DownloadBytes + (Package?.Bytes ?? 0);
            Advance("upload", (long)(sending * upload), sending);
            if (state == UtilityCardState.Failed)
                MarkFailed("upload");
        }
        State = state;
        OnPropertyChanged(nameof(ElapsedText));
        OnPropertyChanged(nameof(HeaderNote));
    }

    // ---------------------------------------------------------------- install

    /// <summary>One thing at a time on the board: not while the Python card installs.</summary>
    private bool PythonIsBusy => _owner.State == UtilityCardState.Installing;

    private bool CanInstall() => Spec is not null && Package is not null && !PythonIsBusy
                                 && (State is UtilityCardState.NotInstalled or UtilityCardState.Failed || NeedsUpdate);

    /// <summary>[설치]: shows what will happen before anything does.</summary>
    [RelayCommand(CanExecute = nameof(CanInstall))]
    private void Install()
    {
        ErrorTitle = ErrorHelp = "";
        State = UtilityCardState.Confirm;
    }

    [RelayCommand]
    private void CancelConfirm() => State = BoardState is { Usable: true } ? UtilityCardState.Installed : UtilityCardState.NotInstalled;

    private bool CanStartInstall() => Spec is not null && Package is not null && !PythonIsBusy
                                      && State is UtilityCardState.Confirm or UtilityCardState.Failed;

    [RelayCommand(CanExecute = nameof(CanStartInstall))]
    private async Task StartInstallAsync()
    {
        if (Spec is null || Package is null || Catalog is null || Board.Ssh is not { } ssh || ComponentCatalog.Find() is not { } components)
            return;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var withPython = !HasPython && Python is not null;
        _pythonCameAlong = false;
        _shownElapsed = null;
        PrepareSteps(withPython);
        Overall = 0;
        State = UtilityCardState.Installing;
        _watch.Restart();
        _clock.Start();
        try
        {
            // everything is fetched before the board is touched; the files are kept in the workspace's downloads
            var installer = new ComponentInstaller(components, _services.Workspace.Root, appVersion: AppServices.AppVersion);
            var pythonBytes = withPython ? Python!.Download.Bytes : 0;
            var total = pythonBytes + Spec.DownloadBytes;
            var cached = true;
            string? pythonFile = null;
            if (withPython)
            {
                pythonFile = await BoardUtilityInstaller.FetchAsync(installer, Python!, DownloadFolder, new Progress<BoardUtilityProgress>(p =>
                {
                    cached &= p.Cached || p.Done < p.Total;
                    OnDownload(p.Done, total);
                }), ct);
                _owner.IsDownloaded = true;
            }
            var wheels = await BoardOrtInstaller.FetchAsync(installer, Spec, DownloadFolder, new Progress<BoardUtilityProgress>(p =>
            {
                cached &= p.Cached || p.Done < p.Total;
                OnDownload(pythonBytes + p.Done, total);
            }), ct);
            IsDownloaded = true;
            await Dispatcher.Yield(DispatcherPriority.Background);    // the last reports of the downloads land first
            MarkDownloaded(cached, total);

            if (withPython)
            {
                Advance("python", 0, 0, "보드로 보내는 중");
                var python = await new BoardUtilityInstaller(ssh, Catalog).InstallAsync(Python!, pythonFile!, new Progress<BoardUtilityProgress>(OnPythonProgress), ct);
                _pythonCameAlong = python.Installed;
                _owner.AdoptPython(python);
                MarkPythonInstalled(python);
                _shell.PostLog($"보드 유틸리티: {Python!.Title} 설치 ({Catalog.FolderOf(Python)}) · ONNX Runtime을 넣으려고");
            }

            // the files are packed and the board is called before the first byte moves: the line runs from now on
            Advance("upload", 0, 0, "보낼 준비를 하는 중");
            BoardState = await new BoardOrtInstaller(ssh, Catalog).InstallAsync(Package, wheels, new Progress<BoardUtilityProgress>(OnProgress), ct);
            Board.SetOrt(BoardState);
            await Dispatcher.Yield(DispatcherPriority.Background);
            Finish(StepState.Ok);
            Overall = 1;
            State = BoardState.Usable ? UtilityCardState.Installed : UtilityCardState.NotInstalled;
            IsOpen = true;      // how to use it, right after it went in
            _shell.PostLog($"보드 유틸리티: ONNX Runtime {BoardState.Version} · NPU 실행 공급자 {BoardState.Library} 설치 ({FolderText}, NPU {string.Join(" · ", BoardState.Npus)})");
        }
        catch (OperationCanceledException)
        {
            _shell.PostLog("보드 유틸리티: ONNX Runtime 설치를 멈췄어요");
            await RefreshAfterStopAsync();
        }
        catch (BoardUtilityException ex)
        {
            MarkFailed(ex.Stage);
            ShowFailure(ex.Message, ex.Help, ex.Detail);
        }
        catch (BoardException ex)
        {
            MarkFailed("upload");
            ShowFailure(ex.Message, "보드가 켜져 있고 연결돼 있는지 확인하고 다시 시도해 주세요.", ex.Detail);
        }
        finally
        {
            IsStopping = false;
            _watch.Stop();
            _clock.Stop();
            OnPropertyChanged(nameof(ElapsedText));
            OnPropertyChanged(nameof(HeaderNote));
        }
    }

    /// <summary>After [취소]: what the board has now (the app's Python may have gone in before the stop).</summary>
    private async Task RefreshAfterStopAsync()
    {
        State = UtilityCardState.NotInstalled;
        await RefreshAsync();
        if (_pythonCameAlong)
            await _owner.ReadPythonAsync();
    }

    /// <summary>
    /// [취소] was pressed: the install is ending. On a real board that takes some seconds (the upload stops, what was
    /// put on the board is removed, the board is read again), so the card says it at once.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderNote), nameof(ChipText), nameof(PutText))]
    [NotifyCanExecuteChangedFor(nameof(CancelInstallCommand))]
    private bool _isStopping;

    private bool CanCancelInstall() => !IsStopping;

    [RelayCommand(CanExecute = nameof(CanCancelInstall))]
    private void CancelInstall()
    {
        if (State != UtilityCardState.Installing)
            return;
        IsStopping = true;
        _cts?.Cancel();
    }

    [RelayCommand]
    private Task RetryAsync() => StartInstallAsync();

    [RelayCommand]
    private void CloseError()
    {
        ErrorTitle = ErrorHelp = "";
        State = BoardState is { Usable: true } ? UtilityCardState.Installed : UtilityCardState.NotInstalled;
    }

    private void PrepareSteps(bool withPython)
    {
        Steps.Clear();
        Steps.Add(new UtilityStepRow("download", "받기", DownloadDetail(withPython, IsDownloaded && (!withPython || _owner.IsDownloaded))));
        if (withPython)
            Steps.Add(new UtilityStepRow("python", $"{PythonName} 먼저 설치", "보드에 앱의 파이썬이 없어서 먼저 넣어요"));
        Steps.Add(new UtilityStepRow("upload", "보드로 보내기"));
        Steps.Add(new UtilityStepRow("unpack", "보드에 넣기", $"앱의 {PythonName}에 연결해요"));
        Steps.Add(new UtilityStepRow("check", "NPU를 알아보는지 확인", "ONNX Runtime이 NPU 실행 공급자를 불러오는지 봐요"));
        // the downloads and the way to the board are most of the time; with Python there is more of both
        _shares = withPython
            ? new() { ["download"] = (0, 0.3), ["python"] = (0.3, 0.25), ["upload"] = (0.55, 0.33), ["unpack"] = (0.88, 0.04), ["check"] = (0.92, 0.08) }
            : new() { ["download"] = (0, 0.35), ["upload"] = (0.35, 0.5), ["unpack"] = (0.85, 0.05), ["check"] = (0.9, 0.1) };
        _withPython = withPython;
    }

    private bool _withPython;

    private static string DownloadDetail(bool withPython, bool cached) => cached
        ? "이 PC에 받아 둔 파일을 써요"
        : withPython ? "파이썬 · ONNX Runtime · numpy 공식 배포판" : "ONNX Runtime · numpy 공식 배포판 (PyPI)";

    /// <summary>A line moves on: the lines before it are done, this one runs (with a bar while bytes move).</summary>
    private void Advance(string key, long done, long total, string? detail = null)
    {
        var index = Steps.ToList().FindIndex(s => s.Key == key);
        if (index < 0 || Steps[index].State == StepState.Ok)
            return;     // a report that comes after its line was done
        for (var i = 0; i < index; i++)
            if (Steps[i].State != StepState.Ok)
            {
                Steps[i].State = StepState.Ok;
                Steps[i].Fraction = -1;
            }
        var step = Steps[index];
        step.State = StepState.Running;
        var fraction = total > 0 ? Math.Clamp((double)done / total, 0, 1) : 0;
        if (total > 0)
        {
            step.Fraction = fraction;
            step.Right = $"{fraction * 100:0}%";
            step.Detail = detail ?? $"{BoardAgent.Mb(done)} / {BoardAgent.Mb(total)}";
        }
        else
        {
            step.Fraction = -1;
            step.Right = "";
            if (detail is not null)
                step.Detail = detail;
        }
        if (_shares.TryGetValue(key, out var share))
            Overall = Math.Max(Overall, share.Start + share.Share * fraction);
    }

    private void OnDownload(long done, long total) => Advance("download", done, total);

    /// <summary>Fetched and checked: the line says where the files came from again, and how big they are.</summary>
    private void MarkDownloaded(bool cached, long total)
    {
        if (Steps.FirstOrDefault(s => s.Key == "download") is not { } step)
            return;
        step.State = StepState.Ok;
        step.Fraction = -1;
        step.Detail = DownloadDetail(_withPython, cached);
        step.Right = $"{BoardAgent.Mb(total)} · 확인됨";
        if (_shares.TryGetValue("download", out var share))
            Overall = Math.Max(Overall, share.Start + share.Share);
    }

    /// <summary>The app's Python is on the board: its line says so, not the last thing that was going on.</summary>
    private void MarkPythonInstalled(BoardUtilityState python)
    {
        if (Steps.FirstOrDefault(s => s.Key == "python") is not { } step)
            return;
        step.State = StepState.Ok;
        step.Fraction = -1;
        step.Right = "";
        step.Detail = python.Version is { Length: > 0 } version ? $"설치했어요 · {version}" : "설치했어요";
        if (_shares.TryGetValue("python", out var share))
            Overall = Math.Max(Overall, share.Start + share.Share);
    }

    /// <summary>The app's Python on its way to the board, as one line of this install.</summary>
    private void OnPythonProgress(BoardUtilityProgress p)
    {
        switch (p.Step)
        {
            case "upload" when p.Total > 0:
                Advance("python", p.Done, p.Total, $"보드로 보내는 중 · {BoardAgent.Mb(p.Done)} / {BoardAgent.Mb(p.Total)}");
                break;
            case "unpack":
                Advance("python", 0, 0, "보드에 푸는 중");
                Overall = Math.Max(Overall, _shares["python"].Start + _shares["python"].Share * 0.85);
                break;
            case "check":
                Advance("python", 0, 0, "도는지 확인하는 중");
                break;
        }
    }

    private void OnProgress(BoardUtilityProgress p) => Advance(p.Step, p.Done, p.Total);

    private void Finish(StepState state)
    {
        foreach (var s in Steps)
        {
            if (s.State != StepState.Ok)
                s.State = state;
            s.Fraction = -1;
        }
    }

    /// <summary>The line that was running is the one that failed; before any ran, the one the failure names.</summary>
    private void MarkFailed(string stage)
    {
        var step = Steps.FirstOrDefault(s => s.State == StepState.Running)
                   ?? Steps.FirstOrDefault(s => s.Key == (stage is "space" or "remove" ? "upload" : stage))
                   ?? Steps.FirstOrDefault(s => s.State != StepState.Ok);
        if (step is null)
            return;
        step.State = StepState.Bad;
        step.Fraction = -1;
    }

    private void ShowFailure(string title, string help, string? detail)
    {
        ErrorTitle = title;
        ErrorHelp = help;
        State = UtilityCardState.Failed;
        _shell.PostLog($"보드 유틸리티: {title}{(string.IsNullOrWhiteSpace(detail) ? "" : " · " + detail.Trim())}");
    }

    // ---------------------------------------------------------------- installed

    private bool CanRemove() => State == UtilityCardState.Installed && !PythonIsBusy;

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private async Task RemoveAsync()
    {
        if (Spec is null || Catalog is null || Board.Ssh is not { } ssh)
            return;
        if (!_services.Dialogs.Confirm("보드에서 ONNX Runtime과 NPU 실행 공급자를 지울까요?",
                "앱의 파이썬과 보드에 넣어 둔 모델 파일은 그대로예요.", "지우기", danger: true))
            return;
        State = UtilityCardState.Loading;
        try
        {
            BoardState = await new BoardOrtInstaller(ssh, Catalog).RemoveAsync();
            Board.SetOrt(BoardState);
            State = BoardState.Usable ? UtilityCardState.Installed : UtilityCardState.NotInstalled;
            IsOpen = false;
            _shell.PostLog("보드 유틸리티: ONNX Runtime과 NPU 실행 공급자를 지웠어요");
        }
        catch (BoardUtilityException ex)
        {
            ShowFailure(ex.Message, ex.Help, ex.Detail);
        }
        catch (BoardException ex)
        {
            ShowFailure(ex.Message, "보드가 켜져 있고 연결돼 있는지 확인해 주세요.", ex.Detail);
        }
    }

    /// <summary>The folder is on the board, whether or not the app's Python still finds it.</summary>
    internal bool IsOnBoard => BoardState is { Installed: true };

    /// <summary>Takes ONNX Runtime off the board after the app's Python went (its link went with it): nothing could run it.</summary>
    internal async Task RemoveWithPythonAsync()
    {
        if (Spec is null || Catalog is null || Board.Ssh is not { } ssh)
            return;
        if (!IsOnBoard)
        {
            await RefreshAsync();
            return;
        }
        try
        {
            BoardState = await new BoardOrtInstaller(ssh, Catalog).RemoveAsync();
            Board.SetOrt(BoardState);
            _shell.PostLog("보드 유틸리티: ONNX Runtime과 NPU 실행 공급자를 지웠어요 (앱의 파이썬과 같이)");
        }
        catch (Exception e) when (e is BoardUtilityException or BoardException)
        {
            _shell.PostLog("보드 유틸리티: ONNX Runtime을 지우지 못했어요 · " + e.Message);
        }
        IsOpen = false;
        State = BoardState is { Usable: true } ? UtilityCardState.Installed : UtilityCardState.NotInstalled;
    }

    [RelayCommand]
    private void CopySnippet()
    {
        try
        {
            System.Windows.Clipboard.SetText(Snippet.Replace("\n", Environment.NewLine));
            _shell.PostLog("ONNX Runtime으로 쓰는 코드를 복사했어요");
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // another program holds the clipboard; nothing is lost by trying again
        }
    }

    /// <summary>The pages of the official files (PyPI): each names its license.</summary>
    [RelayCommand]
    private void OpenLicense()
    {
        foreach (var url in Spec?.Downloads.Select(d => d.LicenseUrl).Where(u => !string.IsNullOrEmpty(u)).Distinct() ?? [])
            _services.Dialogs.OpenUrl(url!);
    }
}
