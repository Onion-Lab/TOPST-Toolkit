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
using TopstToolkit.Engine;

namespace TopstToolkit.App.ViewModels;

/// <summary>Where the card of a utility is: what it shows and which buttons it has.</summary>
public enum UtilityCardState
{
    /// <summary>Reading what the board has.</summary>
    Loading,
    NotInstalled,
    /// <summary>[설치] was pressed: what will be fetched, how much room it takes, where it goes, then [설치 시작].</summary>
    Confirm,
    Installing,
    Installed,
    Failed,
}

/// <summary>One line of a utility's install: the same shape as a line of the 구성 요소 install.</summary>
public partial class UtilityStepRow(string key, string title, string detail = "") : ObservableObject
{
    public string Key { get; } = key;
    public string Title { get; } = title;
    [ObservableProperty] private StepState _state;
    [ObservableProperty] private string _detail = detail;
    /// <summary>0..1 while bytes move; -1 when the line has no bar.</summary>
    [ObservableProperty] private double _fraction = -1;
    [ObservableProperty] private string _right = "";

    public bool HasBar => Fraction >= 0;
    partial void OnFractionChanged(double value) => OnPropertyChanged(nameof(HasBar));
}

/// <summary>
/// 보드 › 유틸리티 (design §5.10, docs/mockups/mockup-board-python.html): programs the user may put on the board,
/// none of which the board page needs: Python 3.12 (this class), ONNX Runtime with the NPU execution provider
/// (<see cref="Ort"/>) and libraries (<see cref="Libraries"/>).
/// </summary>
public partial class BoardUtilitiesViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly ShellViewModel _shell;
    private readonly DispatcherTimer _clock;
    private readonly Stopwatch _watch = new();
    private CancellationTokenSource? _cts;

    public BoardUtilitiesViewModel(AppServices services, ShellViewModel shell)
    {
        _services = services;
        _shell = shell;
        _clock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) =>
        {
            OnPropertyChanged(nameof(ElapsedText));
            OnPropertyChanged(nameof(HeaderNote));
        }, Dispatcher.CurrentDispatcher);
        var helpers = EngineLayout.FindHelpersDir() ?? EngineLayout.FindHelpersDir(AppContext.BaseDirectory);
        try
        {
            if (helpers is not null && File.Exists(BoardUtilityCatalog.PathIn(helpers)))
                Catalog = BoardUtilityCatalog.Load(BoardUtilityCatalog.PathIn(helpers));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            Catalog = null;
        }
        Python = Catalog?.Utilities.FirstOrDefault(u => u.Id == "python");
        Libraries = new BoardLibrariesViewModel(services, shell);
        Libraries.PropertyChanged += OnLibrariesChanged;
        Ort = new BoardOrtViewModel(services, shell, this, helpers);
        Ort.PropertyChanged += OnOrtChanged;
        if (Python is null)
            Problem = "보드 유틸리티 목록(engine\\board\\utilities.json)을 찾지 못했어요. TOPST Toolkit을 다시 설치해 주세요.";
    }

    public BoardUtilityCatalog? Catalog { get; }
    public BoardUtilitySpec? Python { get; }
    /// <summary>The library card under the programs (docs/mockups/mockup-board-libraries.html).</summary>
    public BoardLibrariesViewModel Libraries { get; }
    /// <summary>ONNX Runtime with the NPU execution provider, the second program (docs/mockups/mockup-onnxruntime.html).</summary>
    public BoardOrtViewModel Ort { get; }
    private BoardConnection Board => _shell.Board;

    [ObservableProperty] private string _problem = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChipText), nameof(ChipKind), nameof(Title), nameof(IsNotInstalled), nameof(IsConfirm), nameof(IsInstalling),
        nameof(IsInstalled), nameof(IsFailed), nameof(IsLoading), nameof(IsSelected), nameof(PutText), nameof(Meta), nameof(ShowsDescription),
        nameof(ShowsMeta), nameof(HeaderNote), nameof(ShowsPythonCard), nameof(PillTitle), nameof(PillTip), nameof(PythonPutText))]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand), nameof(StartInstallCommand), nameof(RemoveCommand))]
    private UtilityCardState _state = UtilityCardState.Loading;

    /// <summary>What the board has (null until read).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(Meta), nameof(InstalledMeta), nameof(CommandLine), nameof(CommandHelp), nameof(PutText),
        nameof(FreeText), nameof(CommandName), nameof(SpaceText), nameof(PillTitle), nameof(PythonPutText), nameof(FreeOnBoardText))]
    private BoardUtilityState? _boardState;

    /// <summary>This PC downloaded the file before: the install sends it without downloading.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Meta), nameof(DownloadText))]
    private bool _isDownloaded;

    [ObservableProperty] private string _errorTitle = "";
    [ObservableProperty] private string _errorHelp = "";
    [ObservableProperty] private double _overall;

    /// <summary>What it is for: before it is installed (and while the user decides).</summary>
    public bool ShowsDescription => State is UtilityCardState.NotInstalled or UtilityCardState.Confirm or UtilityCardState.Loading;
    public bool ShowsMeta => State == UtilityCardState.NotInstalled;

    /// <summary>The line under the name while installing, once installed, and after a failure.</summary>
    public string HeaderNote => State switch
    {
        UtilityCardState.Installing => IsStopping ? "멈추는 중이에요. 보드에 넣던 것은 지워요." : $"{ElapsedText} · 받은 뒤 SHA-256을 확인해요",
        UtilityCardState.Installed => InstalledMeta,
        UtilityCardState.Failed => "보드는 그대로예요. 쓰던 임시 파일은 지웠어요.",
        _ => "",
    };

    public bool IsLoading => State == UtilityCardState.Loading;
    public bool IsNotInstalled => State == UtilityCardState.NotInstalled;
    public bool IsConfirm => State == UtilityCardState.Confirm;
    public bool IsInstalling => State == UtilityCardState.Installing;
    public bool IsInstalled => State == UtilityCardState.Installed;
    public bool IsFailed => State == UtilityCardState.Failed;
    /// <summary>The card stands out (blue edge) while the user is in the middle of something with it.</summary>
    public bool IsSelected => State is UtilityCardState.Confirm or UtilityCardState.Installing or UtilityCardState.Failed;

    public ObservableCollection<UtilityStepRow> Steps { get; } = [];

    // ---------------------------------------------------------------- what the card says

    public string Title => IsInstalled && BoardState?.Version is { Length: > 0 } v ? $"파이썬 {v}" : Python?.Title ?? "파이썬";

    public string ChipText => State switch
    {
        UtilityCardState.Loading => "확인 중",
        UtilityCardState.Installing => IsStopping ? "멈추는 중" : $"설치 중 {Overall * 100:0}%",
        UtilityCardState.Installed => "설치됨",
        UtilityCardState.Failed => "설치 못 함",
        _ => "설치 안 됨",
    };

    public ChipKind ChipKind => State switch
    {
        UtilityCardState.Installing => ChipKind.Running,
        UtilityCardState.Installed => ChipKind.Ok,
        UtilityCardState.Failed => ChipKind.Bad,
        _ => ChipKind.Muted,
    };

    public string Description => "보드에서 파이썬 스크립트를 직접 돌릴 때 써요. ONNX Runtime을 파이썬으로 쓸 때도 필요해요.";

    /// <summary>"받기 28.1 MB · 보드에 약 90 MB", and the board's own Python when it has one.</summary>
    public string Meta
    {
        get
        {
            if (Python is null)
                return "";
            var fetch = IsDownloaded ? "이 PC에 받아 둠" : $"받기 {BoardAgent.Mb(Python.Download.Bytes)}";
            var text = $"{fetch} · 보드에 약 {BoardAgent.Mb(Python.InstalledBytes)}";
            if (!IsInstalled && BoardState?.BoardCommands.TryGetValue("python3", out var own) == true)
                text += $" · 보드에 원래 {(own.Length > 0 ? own.Replace("Python", "파이썬", StringComparison.Ordinal) : "파이썬")}도 있어요";
            return text;
        }
    }

    public string DownloadText => Python is null ? "" : IsDownloaded
        ? $"파이썬 {Python.Version} 공식 배포판 · 이 PC에 받아 둠"
        : $"파이썬 {Python.Version} 공식 배포판 · {BoardAgent.Mb(Python.Download.Bytes)}";

    public string SpaceText => Python is null ? "" : $"약 {BoardAgent.Mb(Python.InstalledBytes)}";
    public string FreeText => BoardState is { FreeBytes: > 0 } s ? $"({BoardAgent.Mb(s.FreeBytes)} 남음)" : "";
    public string FolderText => Python is null || Catalog is null ? "" : Catalog.FolderOf(Python);
    public string RootText => Catalog?.Root ?? "/opt/topst-toolkit";

    /// <summary>
    /// What starts it: the command it gets (or got), <c>python3</c>, or <c>python3.12</c> where the board has a python3 of
    /// its own. Where the board has both names of its own the app makes no command: then it is the program's path.
    /// </summary>
    public string CommandName => Python is null ? "python3" : BoardState is { } s
        ? (s.Installed ? s.Command(Python) : s.PlannedCommand(Python)) ?? $"{FolderText}/{Python.Program}"
        : Python.Commands[^1];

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

    public string CommandLine => $"{CommandName} 내_스크립트.py";

    public string CommandHelp => BoardState?.BoardCommands.TryGetValue("python3", out var own) == true
        ? $"보드에 원래 있던 python3({(own.Length > 0 ? own.Replace("Python ", "", StringComparison.Ordinal) : "버전 모름")})는 그대로 두고, 이 파이썬은 {CommandName}로 써요."
        : $"{CommandName} 명령이 이 파이썬을 가리켜요.";

    /// <summary>The right column: what the app put into its folder on the board.</summary>
    public string PutText => BoardState is { Installed: true } s ? $"파이썬 · 약 {BoardAgent.Mb(s.Bytes > 0 ? s.Bytes : Python?.InstalledBytes ?? 0)}" : IsLoading ? "확인 중" : "없음";

    /// <summary>The right column's 파이썬 line.</summary>
    public string PythonPutText => BoardState is { Installed: true } s ? $"약 {BoardAgent.Mb(s.Bytes > 0 ? s.Bytes : Python?.InstalledBytes ?? 0)}" : IsLoading ? "확인 중" : "없음";

    public string BoardFreeText => BoardState is { FreeBytes: > 0 } s ? $"{BoardAgent.Mb(s.FreeBytes)} 남음" : "";

    /// <summary>The board's free space, from whichever of the cards read it last.</summary>
    public string FreeOnBoardText => _freeOnBoard.Length > 0 ? _freeOnBoard
        : BoardFreeText.Length > 0 ? BoardFreeText : Ort.BoardFreeText.Length > 0 ? Ort.BoardFreeText : Libraries.BoardFreeText;

    private string _freeOnBoard = "";

    private void NoteFree(string text)
    {
        if (text.Length == 0)
            return;
        _freeOnBoard = text;
        OnPropertyChanged(nameof(FreeOnBoardText));
    }

    /// <summary>The right column's second card: what to know about ONNX Runtime while its card is in use, else how libraries are found.</summary>
    public bool ShowsLibraryNotes => !Ort.ShowsNotes;

    // ---------------------------------------------------------------- the programs' pills (mockup-board-libraries.html)

    /// <summary>The installed Python's card opened from its pill.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsPythonCard), nameof(PillTip))]
    private bool _isPythonOpen;

    /// <summary>The whole Python card: while it is not there, while the user is in the middle of it, or opened from its pill.</summary>
    public bool ShowsPythonCard => Python is not null && (State is UtilityCardState.NotInstalled or UtilityCardState.Confirm or UtilityCardState.Installing
        or UtilityCardState.Failed || (State == UtilityCardState.Installed && IsPythonOpen));

    public string PillTitle => IsInstalled && BoardState?.Version is { Length: > 0 } v ? $"파이썬 {v}" : "파이썬";
    public string PillTip => !IsInstalled ? "앱의 파이썬 3.12를 보드에 설치할 수 있어요" : IsPythonOpen ? "파이썬 칸 접기" : "파이썬 칸 열기 (쓰는 법, 지우기)";

    [RelayCommand]
    private void TogglePython() => IsPythonOpen = !IsPythonOpen;

    public string ElapsedText => (_shownElapsed ?? _watch.Elapsed) is var e && (_shownElapsed is not null || _watch.IsRunning || e > TimeSpan.Zero)
        ? $"지난 시간 {(int)e.TotalMinutes:00}:{e.Seconds:00}" : "";

    partial void OnOverallChanged(double value) => OnPropertyChanged(nameof(ChipText));
    partial void OnBoardStateChanged(BoardUtilityState? value)
    {
        OnPropertyChanged(nameof(BoardFreeText));
        OnPropertyChanged(nameof(HeaderNote));
        NoteFree(BoardFreeText);
        Ort?.OnPythonChanged();
    }

    partial void OnStateChanged(UtilityCardState value) => Ort?.OnPythonChanged();

    private void OnLibrariesChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BoardLibrariesViewModel.BoardFreeText))
        {
            NoteFree(Libraries.BoardFreeText);
            OnPropertyChanged(nameof(FreeOnBoardText));
        }
    }

    private void OnOrtChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(BoardOrtViewModel.BoardFreeText):
                NoteFree(Ort.BoardFreeText);
                break;
            case nameof(BoardOrtViewModel.ShowsNotes):
                OnPropertyChanged(nameof(ShowsLibraryNotes));
                break;
            case nameof(BoardOrtViewModel.State):
                // one thing at a time on the board: no Python install or removal while ONNX Runtime goes in
                InstallCommand.NotifyCanExecuteChanged();
                StartInstallCommand.NotifyCanExecuteChanged();
                RemoveCommand.NotifyCanExecuteChanged();
                break;
        }
    }

    // ---------------------------------------------------------------- reading the board

    public Task Ready { get; private set; } = Task.CompletedTask;

    /// <summary>Reads what the board has, when the tab shows (not in the middle of an install); the other cards too.</summary>
    public Task RefreshAsync()
    {
        var libraries = Libraries.RefreshAsync();
        var ort = Ort.RefreshAsync();
        var python = State is UtilityCardState.Installing or UtilityCardState.Confirm || Ort.IsInstalling ? Task.CompletedTask : ReadAsync();
        return Ready = Task.WhenAll(python, libraries, ort);
    }

    /// <summary>Reads the Python card again (the ONNX Runtime card put Python on the board, then stopped).</summary>
    internal Task ReadPythonAsync() => State is UtilityCardState.Installing or UtilityCardState.Confirm ? Task.CompletedTask : ReadAsync();

    /// <summary>The ONNX Runtime card put the app's Python on the board on its way: this card shows it as installed.</summary>
    internal void AdoptPython(BoardUtilityState state)
    {
        BoardState = state;
        IsDownloaded = true;
        ErrorTitle = ErrorHelp = "";
        State = state.Installed ? UtilityCardState.Installed : UtilityCardState.NotInstalled;
        // Python packages can go to the board now
        _ = Libraries.RefreshAsync();
    }

    private async Task ReadAsync()
    {
        if (Python is null || Catalog is null || !Board.IsConnected || Board.Ssh is not { } ssh)
            return;
        State = UtilityCardState.Loading;
        try
        {
            IsDownloaded = await BoardUtilityInstaller.DownloadedAsync(Python, DownloadFolder) is not null;
            BoardState = await new BoardUtilityInstaller(ssh, Catalog).ReadAsync(Python);
            State = BoardState.Installed ? UtilityCardState.Installed : UtilityCardState.NotInstalled;
        }
        catch (BoardException ex)
        {
            // only the reading failed: the card stays usable and says why above it
            Problem = $"{ex.Message}. 보드가 켜져 있고 연결돼 있는지 확인해 주세요.";
            _shell.PostLog("보드 유틸리티: " + ex.Message + (ex.Detail is { Length: > 0 } d ? " · " + d.Trim() : ""));
            State = UtilityCardState.NotInstalled;
            return;
        }
        Problem = Python is null ? Problem : "";
    }

    private string DownloadFolder => BoardUtilityInstaller.DownloadFolderIn(_services.Workspace.DownloadsDir);

    /// <summary>For the screen capture (design checks): a state of the card without a board.</summary>
    internal void ShowForCapture(UtilityCardState state, BoardUtilityState? board, bool downloaded = false, string error = "", string help = "",
        double upload = 0.45, TimeSpan? elapsed = null)
    {
        BoardState = board;
        IsDownloaded = downloaded;
        ErrorTitle = error;
        ErrorHelp = help;
        _shownElapsed = elapsed;
        if (state == UtilityCardState.Installing && Python is not null)
        {
            PrepareSteps();
            Overall = 0;
            OnProgress(new BoardUtilityProgress("download", Python.Download.Bytes, Python.Download.Bytes, Cached: downloaded));
            OnProgress(new BoardUtilityProgress("upload", (long)(Python.Download.Bytes * upload), Python.Download.Bytes));
        }
        State = state;
        OnPropertyChanged(nameof(ElapsedText));
        OnPropertyChanged(nameof(HeaderNote));
    }

    private TimeSpan? _shownElapsed;

    // ---------------------------------------------------------------- install

    private bool CanInstall() => Python is not null && !Ort.IsInstalling && State is UtilityCardState.NotInstalled or UtilityCardState.Failed;

    /// <summary>[설치]: shows what will happen before anything does.</summary>
    [RelayCommand(CanExecute = nameof(CanInstall))]
    private void Install()
    {
        ErrorTitle = ErrorHelp = "";
        State = UtilityCardState.Confirm;
    }

    [RelayCommand]
    private void CancelConfirm() => State = BoardState is { Installed: true } ? UtilityCardState.Installed : UtilityCardState.NotInstalled;

    private bool CanStartInstall() => !Ort.IsInstalling && State is UtilityCardState.Confirm or UtilityCardState.Failed;

    [RelayCommand(CanExecute = nameof(CanStartInstall))]
    private async Task StartInstallAsync()
    {
        if (Python is null || Catalog is null || Board.Ssh is not { } ssh || ComponentCatalog.Find() is not { } components)
            return;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        PrepareSteps();
        Overall = 0;
        State = UtilityCardState.Installing;
        _watch.Restart();
        _clock.Start();
        var progress = new Progress<BoardUtilityProgress>(OnProgress);
        try
        {
            // the file is kept in the workspace's downloads (a board's utility belongs to no component of the PC)
            var installer = new ComponentInstaller(components, _services.Workspace.Root, appVersion: AppServices.AppVersion);
            var file = await BoardUtilityInstaller.FetchAsync(installer, Python, DownloadFolder, progress, ct);
            IsDownloaded = true;
            BoardState = await new BoardUtilityInstaller(ssh, Catalog).InstallAsync(Python, file, progress, ct);
            Finish("check", StepState.Ok, BoardState.Version is { } v ? $"파이썬 {v}" : "");
            Overall = 1;
            State = BoardState.Installed ? UtilityCardState.Installed : UtilityCardState.NotInstalled;
            _shell.PostLog($"보드 유틸리티: {Python.Title} 설치 ({FolderText}, {CommandName})");
            // Python packages can go to the board now, and ONNX Runtime has what it goes into
            _ = Libraries.RefreshAsync();
            _ = Ort.RefreshAsync();
        }
        catch (OperationCanceledException)
        {
            _shell.PostLog($"보드 유틸리티: {Python.Title} 설치를 멈췄어요");
            await ReadAsync();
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
        }
    }

    /// <summary>
    /// [취소] was pressed: the install is ending. On a real board that takes some seconds (the upload stops, what was
    /// put on the board is removed, the board is read again), so the card says it at once.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderNote), nameof(ChipText))]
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
        State = BoardState is { Installed: true } ? UtilityCardState.Installed : UtilityCardState.NotInstalled;
    }

    private void PrepareSteps()
    {
        Steps.Clear();
        Steps.Add(new UtilityStepRow("download", "받기", IsDownloaded ? "이 PC에 받아 둔 파일을 써요" : "공식 배포판 (python-build-standalone)"));
        Steps.Add(new UtilityStepRow("upload", "보드로 보내기"));
        Steps.Add(new UtilityStepRow("unpack", "보드에 풀기", "앱 전용 폴더에만 풀어요"));
        Steps.Add(new UtilityStepRow("check", "도는지 확인"));
    }

    /// <summary>The download counts 40% of the bar, the upload 40%, unpacking and the check 10% each.</summary>
    private static readonly Dictionary<string, (double Start, double Share)> Shares = new()
    {
        ["download"] = (0, 0.4), ["upload"] = (0.4, 0.4), ["unpack"] = (0.8, 0.1), ["check"] = (0.9, 0.1),
    };

    private void OnProgress(BoardUtilityProgress p)
    {
        var index = Steps.ToList().FindIndex(s => s.Key == p.Step);
        if (index < 0)
            return;
        for (var i = 0; i < index; i++)
            if (Steps[i].State != StepState.Ok)
            {
                Steps[i].State = StepState.Ok;
                Steps[i].Fraction = -1;
            }
        var step = Steps[index];
        step.State = StepState.Running;
        var fraction = p.Total > 0 ? Math.Clamp((double)p.Done / p.Total, 0, 1) : 0;
        if (p.Step is "download" or "upload" && p.Total > 0 && !p.Cached)
        {
            step.Fraction = fraction;
            step.Right = $"{fraction * 100:0}%";
            step.Detail = $"{BoardAgent.Mb(p.Done)} / {BoardAgent.Mb(p.Total)}";
        }
        if (p.Cached || (p.Step == "download" && fraction >= 1))
        {
            // fetched and checked: the line says where it came from again, and how big it is
            step.State = StepState.Ok;
            step.Fraction = -1;
            step.Detail = p.Cached ? "이 PC에 받아 둔 파일을 써요" : "공식 배포판 (python-build-standalone)";
            step.Right = $"{BoardAgent.Mb(p.Total)} · 확인됨";
        }
        var (start, share) = Shares[p.Step];
        Overall = Math.Max(Overall, start + share * (p.Step is "download" or "upload" ? fraction : 0));
    }

    private void Finish(string key, StepState state, string right)
    {
        foreach (var s in Steps)
        {
            if (s.State != StepState.Ok)
                s.State = state;
            s.Fraction = -1;
            if (s.Key == key && right.Length > 0)
                s.Right = right;
        }
    }

    private void MarkFailed(string stage)
    {
        var key = stage switch { "space" => "upload", "remove" => "check", _ => stage };
        foreach (var s in Steps)
        {
            if (s.Key == key)
            {
                s.State = StepState.Bad;
                s.Fraction = -1;
                break;
            }
        }
    }

    private void ShowFailure(string title, string help, string? detail)
    {
        ErrorTitle = title;
        ErrorHelp = help;
        State = UtilityCardState.Failed;
        _shell.PostLog($"보드 유틸리티: {title}{(string.IsNullOrWhiteSpace(detail) ? "" : " · " + detail.Trim())}");
    }

    // ---------------------------------------------------------------- installed

    private bool CanRemove() => State == UtilityCardState.Installed && !Ort.IsInstalling;

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private async Task RemoveAsync()
    {
        if (Python is null || Catalog is null || Board.Ssh is not { } ssh)
            return;
        var packages = Libraries.PythonPackages;
        var also = packages.Count > 0 ? $" 이 파이썬에 넣은 패키지 {packages.Count}개({string.Join(", ", packages.Take(3).Select(p => p.Title))})도 같이 지워요." : "";
        // ONNX Runtime lives in this Python: without it nothing on the board could run it
        var ort = Ort.IsOnBoard;
        if (ort)
            also += " 이 파이썬에 넣은 ONNX Runtime과 NPU 실행 공급자도 같이 지워요.";
        var command = BoardState?.Command(Python) is { } made ? $" 앱이 만든 {made} 명령도 함께 지워요." : "";
        if (!_services.Dialogs.Confirm($"보드에서 {Python.Name.Object} 지울까요?",
                $"{command}{also} 보드에 원래 있던 파이썬은 그대로예요.".TrimStart(), "지우기", danger: true))
            return;
        State = UtilityCardState.Loading;
        try
        {
            BoardState = await new BoardUtilityInstaller(ssh, Catalog).RemoveAsync(Python);
            State = BoardState.Installed ? UtilityCardState.Installed : UtilityCardState.NotInstalled;
            IsPythonOpen = false;
            _shell.PostLog($"보드 유틸리티: {Python.Name.Object} 지웠어요");
            if (packages.Count > 0)
                await Libraries.RemovePythonPackagesAsync();
            if (ort || Ort.IsOffered)
                await Ort.RemoveWithPythonAsync();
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

    [RelayCommand]
    private void CopyCommand()
    {
        try
        {
            System.Windows.Clipboard.SetText(CommandLine);
            _shell.PostLog("명령을 복사했어요: " + CommandLine);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // another program holds the clipboard; nothing is lost by trying again
        }
    }

    [RelayCommand]
    private void OpenLicense()
    {
        if (Python?.Download.LicenseUrl is { Length: > 0 } url)
            _services.Dialogs.OpenUrl(url);
    }
}
