using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TopstToolkit.App.Controls;
using TopstToolkit.App.Services;
using TopstToolkit.Core.Board;
using TopstToolkit.Core.Pipeline;
using TopstToolkit.Core.Presets;
using TopstToolkit.Core.Projects;
using TopstToolkit.Engine;
using TopstToolkit.Engine.Parsing;

namespace TopstToolkit.App.ViewModels;

public enum PhotoState
{
    Todo,
    Running,
    Done,
    Failed,
}

/// <summary>One picture of a run on the board: its thumbnail, how far it is, and what the board found.</summary>
public partial class BoardPhoto : ObservableObject
{
    public required string Path { get; init; }
    public string Name => System.IO.Path.GetFileName(Path);
    public ImageSource? Thumb { get; init; }
    [ObservableProperty] private PhotoState _state;
    [ObservableProperty] private string _badge = "대기";
    [ObservableProperty] private bool _isSelected;
    public BoardRunFrame? Frame { get; set; }
    /// <summary>What the app's runner found in the same picture, when <see cref="Frame"/> is ONNX Runtime's (기본 실행과 비교).</summary>
    public BoardRunFrame? Basic { get; set; }
    /// <summary>What the PC's simulation found in the same picture (the project's check pictures only).</summary>
    public SimResult? Pc { get; set; }
}

/// <summary>One line of "PC 결과와 비교" or "기본 실행과 비교": what the run on the screen found, and the other side.</summary>
public sealed record BoardCompareRow(Brush Swatch, string Name, string Board, string Pc);

/// <summary>What runs on the board: a project's model (put there first) or one already on the board.</summary>
/// <param name="Ort">How ONNX Runtime runs it (실행 방법 "ONNX Runtime"); null for the app's runner.</param>
public sealed record BoardRunTarget(string RemoteDir, string Title, bool Letterbox, IReadOnlyList<string>? Names, double? PcEstimateMs, BoardOrtRun? Ort = null);

/// <summary>
/// 보드 › 실행 (docs/mockups/mockup-board.html ③ ④): the open project's model — or one already on the board — runs on
/// one NPU with the user's pictures or a video. Frames are made the network's size on the PC before they go
/// (the toolkit's letterbox and resize), the board's boxes come back and the app draws them.
/// <para>
/// 실행 방법 (docs/mockups/mockup-onnxruntime.html ⑦, design §11): "기본" is the app's runner. "ONNX Runtime" runs the
/// model's ONNX Runtime form in the app's Python on the board (the NPU's part on the NPU, the rest on the CPU) and, for
/// pictures, the runner with the same pictures afterwards, so the screen compares the two. One thing runs on the board
/// at a time.
/// </para>
/// </summary>
public partial class BoardRunViewModel : ObservableObject
{
    public const string VideoFilter = "영상 (*.mp4;*.avi;*.mov;*.mkv;*.wmv)|*.mp4;*.avi;*.mov;*.mkv;*.wmv|모든 파일 (*.*)|*.*";

    /// <summary>Previews kept for scrubbing after a run; longer videos keep every n-th.</summary>
    private const int MaxPreviews = 1500;

    private static readonly Color[] Palette =
    [
        Color.FromRgb(0x3D, 0x8A, 0xED), Color.FromRgb(0xD9, 0x77, 0x06), Color.FromRgb(0x1E, 0x9E, 0x75), Color.FromRgb(0x9B, 0x5D, 0xE5),
        Color.FromRgb(0xE0, 0x45, 0x7B), Color.FromRgb(0x0E, 0xA5, 0xB7), Color.FromRgb(0x7C, 0x8A, 0x16), Color.FromRgb(0xC2, 0x41, 0x0C),
    ];

    private readonly AppServices _services;
    private readonly ShellViewModel _shell;
    private readonly BoardViewModel _page;
    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private readonly Dictionary<int, Color> _colors = new();
    private readonly Dictionary<string, string> _deployed = new();
    /// <summary>Projects whose ONNX Runtime form this app wrote since it started, with the build it was written from.</summary>
    private readonly Dictionary<string, string> _ortWritten = new();
    private readonly List<BoardRunFrame> _videoFrames = [];
    private BoardModelInfo? _boardModel;
    private CancellationTokenSource? _run;
    private IReadOnlyList<string>? _names;
    private VideoInfo? _video;
    private int _videoEvery = 1;
    private DispatcherTimer? _player;
    /// <summary>The app set the way back to 기본 (ONNX Runtime is gone, another model): nothing runs again for that.</summary>
    private bool _wayByApp;
    /// <summary>The project and the way of 1 모델 the way here was last set from: it follows a new pick, not every visit.</summary>
    private (string Project, string? Way)? _wayDefault;
    /// <summary>What the model that runs gives for a frame: "obj", "class", or "none" when its outputs cannot be read.</summary>
    private string _runType = "";
    /// <summary>
    /// The same for the app's runner in "기본 실행과 비교": "none" for a model of kind 기타, whose boxes only ONNX Runtime
    /// reads (<see cref="ModelBoxes"/>) — then there is nothing to compare them with.
    /// </summary>
    private string _basicType = "";

    public BoardRunViewModel(AppServices services, ShellViewModel shell, BoardViewModel page)
    {
        _services = services;
        _shell = shell;
        _page = page;
        // what the board has of ONNX Runtime is the connection's to know (보드 › 유틸리티 and 7 내보내기 use it too):
        // the row follows whoever asked the board
        shell.Board.OrtChanged += (_, _) => RefreshWay();
    }

    private BoardConnection Board => _shell.Board;

    public void OnShown()
    {
        RefreshTarget();
        _ = ReadOrtAsync();
    }

    public void OnBoardChanged()
    {
        if (IsVideoRunning && Board.Status is { } s && Board.RunStartTemperature is { } start)
            TemperatureText = $"{start:0} → {s.MaxTemperature:0}°C";
    }

    /// <summary>Completes when the last run (or picture) finished loading; screen captures wait for it.</summary>
    public Task Ready { get; private set; } = Task.CompletedTask;

    /// <summary>The run a change of 실행 방법 started (the pictures that were there, the other way); screen captures wait for it.</summary>
    public Task WayRun { get; private set; } = Task.CompletedTask;

    // ---------------------------------------------------------------- what runs
    [ObservableProperty] private bool _hasTarget;
    [ObservableProperty] private string _targetTitle = "";
    [ObservableProperty] private string _targetCaption = "";
    [ObservableProperty] private bool _isBoardModel;
    [ObservableProperty] private string _emptyTitle = "";
    [ObservableProperty] private string _emptyText = "";
    [ObservableProperty] private string _sizeNote = "";

    /// <summary>The name of a run in the graphs of 보드 › 상태: "영상 · YOLOv8n" (what · the model it runs).</summary>
    public string RunLabel(string what) => TargetTitle is { Length: > 0 } title ? $"{what} · {title}" : what;

    public void RefreshTarget()
    {
        ShowTarget();
        RefreshWay();
    }

    private void ShowTarget()
    {
        if (_boardModel is { } m)
        {
            HasTarget = true;
            IsBoardModel = true;
            TargetTitle = BoardManageViewModel.TitleOf(m);
            TargetCaption = m.ByApp ? "보드에 있는 모델" : "보드 기본 모델";
            SizeNote = m.Input is [var w, var h] ? $"{w}×{h}으로 줄여서 보내요" : "";
            CanUseTestPhotos = false;
            return;
        }
        IsBoardModel = false;
        var project = _shell.Project;
        if (project?.Model is null)
        {
            HasTarget = false;
            EmptyTitle = "실행할 모델이 없어요";
            EmptyText = "프로젝트를 열어 빌드하거나, 보드에 있는 모델을 고르세요.";
            return;
        }
        if (!project.Headline.IsBuilt || BoardProjects.FilesFor(_services.Projects, project) is null)
        {
            HasTarget = false;
            EmptyTitle = "아직 빌드하지 않았어요";
            EmptyText = "4 빌드를 끝내면 보드에 올려 실행할 수 있어요.";
            return;
        }
        HasTarget = true;
        TargetTitle = ShellViewModel.ModelTitle(project);
        TargetCaption = _deployed.TryGetValue(project.Id, out var state) ? state : "실행하면 보드에 올려요";
        SizeNote = ShellViewModel.InputSizeOf(project.Model.Facts) is { } size ? $"{size}으로 줄여서 보내요" : "";
        CanUseTestPhotos = _services.Data.TestImages(project).Count > 0;
    }

    /// <summary>Runs a model that is already on the board (보드에 있는 모델 › 실행).</summary>
    public void UseBoardModel(BoardModelInfo model)
    {
        _boardModel = model;
        ClearPhotos();
        RefreshTarget();
    }

    /// <summary>
    /// 보드 › 관리 › [지우기] took a model folder off the board: the run tab no longer says the project's model is there,
    /// and when it was running that folder it goes back to the project's model.
    /// </summary>
    public void ForgetBoardModel(BoardModelInfo model)
    {
        if (model.Manifest?.Project is { Length: > 0 } id)
            _deployed.Remove(id);
        if (IsRunning)
            return;
        if (_boardModel?.Path == model.Path)
            UseProjectModel();
        else
            RefreshTarget();
    }

    [RelayCommand]
    private void UseProjectModel()
    {
        // back from a model that runs only with ONNX Runtime, which the app ran that way: the way of 1 모델 again
        if (_boardModel is { HasBasic: false })
            _wayDefault = null;
        _boardModel = null;
        ClearPhotos();
        RefreshTarget();
    }

    [RelayCommand]
    private void ChooseBoardModel() => _page.IsManageTab = true;

    // ---------------------------------------------------------------- the way of running
    private const string OrtSlowerHelp = "NPU가 못 하는 뒤쪽 계산을 ONNX Runtime은 CPU로 해서, 기본 실행보다 느릴 수 있어요.";
    private const string OrtSplitHelp = "NPU가 못 하는 나머지 계산을 ONNX Runtime이 보드의 CPU로 해서 시간이 걸려요.";
    private const string OrtTimesOnlyHelp = "이 모델이 내는 값은 앱이 상자나 클래스로 바꿀 수 없어서 시간만 보여요.";
    private const string OrtMissingText = "앱에 ONNX Runtime 실행 파일이 없어요. TOPST Toolkit을 다시 설치해 주세요.";
    private const string SplitNeedsOrtText = "이 모델은 ONNX Runtime으로만 실행할 수 있어요. 보드 › 유틸리티에서 ONNX Runtime을 설치하면 여기서 돌릴 수 있어요.";
    private const string SplitRunnerText = "이 모델은 ONNX Runtime으로만 실행할 수 있어서 앱의 실행기로는 돌릴 수 없어요. 실행 탭에서 ONNX Runtime으로 돌려 보세요.";

    /// <summary>
    /// What runs now runs only with ONNX Runtime (design §11): a project model that is split, or a model on the board
    /// whose folder has no net.so. 기본, the app's runner, cannot run it.
    /// </summary>
    public bool IsOrtOnlyTarget => _boardModel is { } m ? !m.HasBasic : _shell.Project?.Model is { } model && RunWays.IsSplit(model);

    /// <summary>
    /// The line under the picture while such a model cannot run: only once the board said it has no usable ONNX Runtime
    /// of the app (until the board answers nothing, so the line does not send the user to install what may be there).
    /// </summary>
    private string SplitWithoutOrtHelp => IsOrtOnlyTarget && Board.Ort is { Usable: false } ? SplitNeedsOrtText : "";

    /// <summary>The line under the picture for an ONNX Runtime run.</summary>
    private string OrtHelp => IsOrtOnlyTarget ? OrtSplitHelp : OrtSlowerHelp;

    /// <summary>"기본" can be picked: not for a model that runs only with ONNX Runtime.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BasicWayTip))]
    private bool _canWayBasic = true;

    public string BasicWayTip => CanWayBasic ? "앱의 실행기로 돌려요" : "이 모델은 기본 방법으로 돌릴 수 없어요";

    /// <summary>기본: the app's runner (the board's NPU library and the model's net.so), as before.</summary>
    [ObservableProperty] private bool _isWayBasic = true;

    /// <summary>ONNX Runtime with the NPU execution provider, in the app's Python on the board.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HudWay), nameof(CompareTitle), nameof(CompareHead), nameof(CompareOtherHead), nameof(VideoTimeLabel))]
    private bool _isWayOrt;

    /// <summary>The row "실행 방법" shows: the board has the app's ONNX Runtime and what runs now has a form for it.</summary>
    [ObservableProperty] private bool _canChooseWay;

    /// <summary>Under the picture while ONNX Runtime is the way: why it can be slower, and what the app cannot show.</summary>
    [ObservableProperty] private string _wayHelp = "";

    public string HudWay => IsWayOrt ? "ONNX Runtime 결과" : "보드 결과";
    public string CompareTitle => IsWayOrt ? "기본 실행과 비교" : "PC 결과와 비교";
    public string CompareHead => IsWayOrt ? "ONNX Runtime" : "보드";
    public string CompareOtherHead => IsWayOrt ? "기본" : "PC";
    public string VideoTimeLabel => IsWayOrt ? "추론 시간" : "NPU 시간";

    /// <summary>The catalog of what the app puts on the board, when it knows ONNX Runtime; null in an app folder without it.</summary>
    private BoardUtilityCatalog? OrtCatalog => _page.Utilities?.Catalog is { OnnxRuntime: not null } catalog ? catalog : null;

    partial void OnIsWayBasicChanged(bool value)
    {
        if (value) IsWayOrt = false;
    }

    partial void OnIsWayOrtChanged(bool value)
    {
        IsWayBasic = !value;
        OnWayChanged();
    }

    /// <summary>
    /// What is on the screen came from the other way, so it goes. The pictures that were there run again the new way
    /// (a picture runs as soon as it is picked; this is the same), a video waits for [실행].
    /// </summary>
    private void OnWayChanged()
    {
        var files = Photos.Select(p => p.Path).ToList();
        ClearPhotos();
        if (HasVideo)
            ResetVideo();
        Error = "";
        WayHelp = IsWayOrt ? OrtHelp : SplitWithoutOrtHelp;
        if (_wayByApp || files.Count == 0 || !IsPhotoMode || IsRunning || !Board.IsConnected || Board.IsRunning)
            return;
        WayRun = RunPhotosAsync(files);
    }

    /// <summary>
    /// Whether "실행 방법" can be chosen for what runs now. The way goes back to 기본 when ONNX Runtime cannot run it
    /// any more (taken off the board, a model without an ONNX Runtime form).
    /// </summary>
    private void RefreshWay()
    {
        CanChooseWay = HasTarget && Board.Ort is { Usable: true } && OrtCatalog is not null && HasOrtProgram.Value && OrtBlocker() is null;
        var ortOnly = IsOrtOnlyTarget;
        CanWayBasic = !ortOnly;
        // what runs only with ONNX Runtime runs that way; otherwise the way picked on 1 모델 is the first choice here too
        // (mockup-run-way): once per project and way, so a pick made here stays until 1 모델 changes
        if (CanChooseWay && !IsRunning)
        {
            if (ortOnly)
                SetWayByApp(ort: true);
            else if (_boardModel is null && _shell.Project is { Model: { } model } project
                     && (Project: project.Id, Way: RunWays.Of(model)) is var key && key != _wayDefault)
            {
                _wayDefault = key;
                SetWayByApp(ort: key.Way == RunWays.Ort);
            }
        }
        if (!IsRunning && !IsWayOrt)
            WayHelp = SplitWithoutOrtHelp;
        if (CanChooseWay || !IsWayOrt || IsRunning)
            return;
        SetWayByApp(ort: false);
    }

    /// <summary>The app changes the way (ONNX Runtime is gone, the project's way): nothing runs again for that.</summary>
    private void SetWayByApp(bool ort)
    {
        if (IsWayOrt == ort)
            return;
        _wayByApp = true;
        try
        {
            if (ort)
                IsWayOrt = true;
            else
                IsWayBasic = true;
        }
        finally
        {
            _wayByApp = false;
        }
    }

    /// <summary>Why ONNX Runtime cannot run what the tab runs now, as a sentence; null when it can.</summary>
    private string? OrtBlocker()
    {
        if (_boardModel is { } m)
            return m.Manifest?.Ort is { File.Length: > 0 } ? null : "이 모델은 ONNX Runtime용 파일이 보드에 없어요. 프로젝트를 열어 실행하면 함께 올려요.";
        return _shell.Project?.Model is { Format: "onnx" } ? null : OrtFiles.ProblemText("format");
    }

    /// <summary>
    /// Asks the board what it has of ONNX Runtime when nobody asked on this connection yet (one short connection;
    /// nothing is started). A read that fails leaves the row as it is; the board is asked again the next time the tab shows.
    /// </summary>
    private async Task ReadOrtAsync()
    {
        if (OrtCatalog is not null)
            await Board.ReadOrtAsync();
        RefreshWay();
    }

    /// <summary>
    /// [실행 탭에서 돌려 보기] of the ONNX Runtime card: "ONNX Runtime" is chosen, or the tab says why this model cannot
    /// run that way.
    /// </summary>
    public void ShowOrtWay()
    {
        RefreshTarget();
        if (CanChooseWay)
            IsWayOrt = true;
        else if (HasTarget && OrtBlocker() is { } why)
            Error = why;
    }

    private static readonly Lazy<bool> HasOrtProgram = new(() => OrtProgramFile() is { } file && File.Exists(file));

    /// <summary>The program that runs a model with ONNX Runtime on the board: engine\board\ort\ort_serve.py of this app.</summary>
    private static string? OrtProgramFile() =>
        (EngineLayout.FindHelpersDir() ?? EngineLayout.FindHelpersDir(AppContext.BaseDirectory)) is { } helpers ? BoardOrtRun.ScriptFileIn(helpers) : null;

    private static string? OrtProgram()
    {
        try
        {
            return OrtProgramFile() is { } file && File.Exists(file) ? File.ReadAllText(file) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The project's ONNX Runtime form in out\ort, written by this app from the build that is there: once per build
    /// while the app runs (a few seconds; the same build gives the same bytes, so the board keeps its copy). False when
    /// it cannot be written; <see cref="Error"/> says why.
    /// </summary>
    private async Task<bool> WriteOrtModelAsync(TopstToolkit.Core.Projects.ProjectFile project, CancellationToken ct)
    {
        var build = project.Steps.TryGetValue("compile", out var compile) ? $"{compile.Key}@{compile.FinishedAt.ToUnixTimeSeconds()}" : "";
        if (_ortWritten.TryGetValue(project.Id, out var written) && written == build && BoardProjects.OrtFileOf(_services.Projects, project) is not null)
            return true;
        if (_services.Engine is not { } engine)
        {
            Error = "엔진이 없어 ONNX Runtime용 모델을 만들 수 없어요. 홈에서 구성 요소를 설치해 주세요.";
            return false;
        }
        TargetCaption = "ONNX Runtime용 모델을 만드는 중…";
        var result = await new ProjectBuilder(engine, _services.Projects).WriteOrtModelAsync(project, ct);
        ct.ThrowIfCancellationRequested();
        if (!result.Success)
        {
            _ortWritten.Remove(project.Id);
            TargetCaption = _deployed.TryGetValue(project.Id, out var state) ? state : "실행하면 보드에 올려요";
            Error = $"{result.Problem} 실행 방법을 '기본'으로 바꾸면 실행할 수 있어요.";
            return false;
        }
        _ortWritten[project.Id] = build;
        return true;
    }

    /// <summary>
    /// The model on the board, ready to run: a project's model goes there first unless the same files are there
    /// (BoardAgent.DeployAsync), after the checks (NPU memory, storage, the board's NPU library). Null when it cannot run;
    /// <see cref="Error"/> says why.
    /// </summary>
    /// <param name="withOrt">
    /// For a run with ONNX Runtime: the app's program for it goes into the board's /tmp, the project's ONNX Runtime form
    /// is written when this app has not written it from this build yet and goes to the board with the model, and the
    /// checks get their fourth line. The other users of the board (속도 재기, 오래 돌리기) always run the app's runner.
    /// </param>
    public async Task<BoardRunTarget?> PrepareTargetAsync(CancellationToken ct, bool withOrt = false)
    {
        if (!Board.IsConnected || Board.Agent is not { } agent || Board.Status is not { } status)
        {
            Error = "보드에 연결돼 있지 않아요";
            return null;
        }
        BoardOrtState? ort = null;
        BoardUtilityCatalog? catalog = null;
        if (withOrt)
        {
            catalog = OrtCatalog;
            if (catalog is null || OrtProgram() is not { } program)
            {
                Error = OrtMissingText;
                return null;
            }
            if (OrtBlocker() is { } why)
            {
                Error = why;
                return null;
            }
            // one connection: the program goes into the board's /tmp and the board says what it has of ONNX Runtime
            var ssh = Board.Ssh!;
            ort = await new BoardOrtInstaller(ssh, catalog).PrepareRunAsync(program, ct);
            if (ReferenceEquals(Board.Ssh, ssh))
                Board.SetOrt(ort);
        }
        if (_boardModel is { } m)
        {
            // the app's runner (기본, 속도 재기, 오래 돌리기) needs net.so, which a model that runs only with ONNX Runtime has not
            if (!withOrt && !m.HasBasic)
            {
                Error = SplitRunnerText;
                return null;
            }
            var onBoard = await Task.Run(() => BoardModelTarget(m), ct);
            if (!withOrt)
                return onBoard;
            if (BoardAgent.OrtCheck(ort) is { Ok: false } missing)
            {
                Error = $"{missing.Text} · {missing.Detail}";
                return null;
            }
            if (BoardOrtRun.For(catalog!, m.Path, m.Manifest!.Ort!) is not { } onBoardRun)
            {
                Error = OrtMissingText;
                return null;
            }
            return onBoard with { Ort = onBoardRun };
        }
        var project = _shell.Project;
        if (project?.Model is null || !project.Headline.IsBuilt)
        {
            Error = "먼저 4 빌드를 끝내 주세요";
            return null;
        }
        // the app's runner (기본, 속도 재기, 오래 돌리기) needs net.so, which a model that runs only with ONNX Runtime has not
        if (!withOrt && RunWays.IsSplit(project.Model))
        {
            Error = SplitRunnerText;
            return null;
        }
        if (withOrt && !await WriteOrtModelAsync(project, ct))
            return null;
        var title = ShellViewModel.ModelTitle(project);
        // hashing the files and reading the names takes a moment for a big model: not on the screen's thread
        if (await Task.Run(() => BoardProjects.Deployment(_services.Projects, project, title, _services.EngineLayout, withOrt), ct) is not { } deployment)
        {
            Error = "빌드 결과에 보드용 파일이 없어요. 다시 빌드해 주세요.";
            return null;
        }
        var checks = BoardAgent.Checks(status, BoardProjects.NpuBytesNeeded(_services.Projects, project), deployment.Bytes, false).ToList();
        if (withOrt)
            checks.Add(BoardAgent.OrtCheck(ort));
        Checks.Clear();
        foreach (var check in checks)
            Checks.Add(check);
        HasChecks = true;
        if (checks.FirstOrDefault(c => !c.Ok) is { } bad)
        {
            Error = $"{bad.Text} · {bad.Detail}";
            return null;
        }
        TargetCaption = "보드에 올리는 중…";
        var deployed = await agent.DeployAsync(deployment, ct);
        _deployed[project.Id] = deployed.Skipped ? "보드에 있음" : "보드에 올림 · 방금";
        TargetCaption = _deployed[project.Id];
        if (!deployed.Skipped)
            _shell.PostLog($"보드에 올림 {deployed.RemoteDir} · {BoardAgent.Mb(deployed.Bytes)}");
        BoardOrtRun? run = null;
        if (withOrt && (deployment.Manifest.Ort is not { } form || (run = BoardOrtRun.For(catalog!, deployed.RemoteDir, form)) is null))
        {
            Error = OrtMissingText;
            return null;
        }
        return new BoardRunTarget(deployed.RemoteDir, title, project.Options.Convert.Letterbox, deployment.Manifest.Labels, project.Headline.InferenceTimeMs, run);
    }

    /// <summary>
    /// A model that is on the board already: the project it came from gives its letterbox and names when that project
    /// is in this workspace; otherwise its manifest does (the app writes both into topst.json); the board's own two
    /// samples (the toolkit's YOLOv5s and MobileNet-v2) get COCO and ImageNet names.
    /// </summary>
    private BoardRunTarget BoardModelTarget(BoardModelInfo m)
    {
        var title = BoardManageViewModel.TitleOf(m);
        if (m.Manifest?.Project is { Length: > 0 } id && _services.Projects.Load(id) is { } project)
            return new BoardRunTarget(m.Path, title, project.Options.Convert.Letterbox,
                BoardProjects.ClassNames(_services.Projects, project, _services.EngineLayout), project.Headline.InferenceTimeMs);
        if (m.Manifest is { Labels.Count: > 0 } manifest)
            return new BoardRunTarget(m.Path, title, manifest.Letterbox ?? m.Type == "obj", manifest.Labels, null);
        IReadOnlyList<string>? names = null;
        var set = m.ByApp ? null : m.Type == "class" ? "imagenet" : m.Name.Contains("yolo", StringComparison.OrdinalIgnoreCase) ? "coco80" : null;
        if (_services.EngineLayout is { } layout && ProjectBuilder.LabelFileName(set) is { } file && File.Exists(Path.Combine(layout.LabelsDir, file)))
            names = TopstToolkit.Core.Projects.LabelImporter.ReadNames(Path.Combine(layout.LabelsDir, file)).Select(LabelNames.Display).ToList();
        return new BoardRunTarget(m.Path, title, m.Type == "obj", names, null);
    }

    // ---------------------------------------------------------------- input and NPU
    [ObservableProperty] private bool _isPhotoMode = true;
    [ObservableProperty] private bool _isVideoMode;
    [ObservableProperty] private bool _isNpu0 = true;
    [ObservableProperty] private bool _isNpu1;

    public int Npu => IsNpu1 ? 1 : 0;

    partial void OnIsPhotoModeChanged(bool value)
    {
        if (value) IsVideoMode = false;
    }

    partial void OnIsVideoModeChanged(bool value)
    {
        if (value) IsPhotoMode = false;
    }

    partial void OnIsNpu0Changed(bool value)
    {
        if (value) IsNpu1 = false;
    }

    partial void OnIsNpu1Changed(bool value)
    {
        if (value) IsNpu0 = false;
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunVideoCommand), nameof(PickPhotosCommand), nameof(UseTestPhotosCommand), nameof(PickVideoCommand))]
    private bool _isRunning;

    [ObservableProperty] private string _error = "";

    [RelayCommand]
    private void Stop() => _run?.Cancel();

    // ---------------------------------------------------------------- pictures
    public ObservableCollection<BoardPhoto> Photos { get; } = [];
    public ObservableCollection<BoardCheck> Checks { get; } = [];
    public ObservableCollection<BoardCompareRow> CompareRows { get; } = [];

    [ObservableProperty] private bool _hasPhotos;
    [ObservableProperty] private BoardPhoto? _selectedPhoto;
    [ObservableProperty] private BitmapSource? _picture;
    [ObservableProperty] private IReadOnlyList<BoxOverlay> _boxes = [];
    [ObservableProperty] private string _pictureTag = "";
    [ObservableProperty] private string _hudTime = "";
    [ObservableProperty] private bool _hasChecks;
    [ObservableProperty] private bool _hasAverage;
    [ObservableProperty] private string _averageText = "";
    [ObservableProperty] private string _pcEstimateText = "";
    /// <summary>ONNX Runtime: "기본 실행 13.8 ms" next to the average, once the app's runner ran the same pictures.</summary>
    [ObservableProperty] private string _basicTimeText = "";
    /// <summary>What that number is made of ("NPU 9.5 ms + NPU 뒤 계산 4.3 ms").</summary>
    [ObservableProperty] private string? _basicTimeTip;
    /// <summary>ONNX Runtime: the average has its two parts under it, the NPU and the CPU behind it.</summary>
    [ObservableProperty] private bool _hasParts;
    [ObservableProperty] private string _npuPartText = "";
    [ObservableProperty] private string _cpuPartText = "";
    [ObservableProperty] private bool _hasCompare;
    [ObservableProperty] private string _compareChip = "";
    [ObservableProperty] private ChipKind _compareKind = ChipKind.Ok;
    /// <summary>Why the two sides can differ a little; null when the chip needs no explanation.</summary>
    [ObservableProperty] private string? _compareTip;
    [ObservableProperty] private bool _canUseTestPhotos;
    [ObservableProperty] private string _photoSaveText = "";

    private bool CanPick() => !IsRunning;

    [RelayCommand(CanExecute = nameof(CanPick))]
    private async Task PickPhotosAsync()
    {
        var files = _services.Dialogs.PickImages();
        if (files.Count > 0)
            await RunPhotosAsync(files);
    }

    /// <summary>"검사 사진으로": the project's own check pictures, which the PC's results can be compared with.</summary>
    [RelayCommand(CanExecute = nameof(CanPick))]
    private async Task UseTestPhotosAsync()
    {
        if (_shell.Project is { } project)
            await RunPhotosAsync(_services.Data.TestImages(project));
    }

    [RelayCommand]
    private void SelectPhoto(BoardPhoto? photo)
    {
        if (photo is not null)
            SelectedPhoto = photo;
    }

    partial void OnSelectedPhotoChanged(BoardPhoto? value)
    {
        foreach (var p in Photos)
            p.IsSelected = ReferenceEquals(p, value);
        Ready = ShowPhotoAsync(value);
    }

    private void ClearPhotos()
    {
        Photos.Clear();
        HasPhotos = false;
        SelectedPhoto = null;
        Picture = null;
        Boxes = [];
        HasAverage = HasCompare = HasChecks = HasParts = false;
        BasicTimeText = "";
        CompareRows.Clear();
        Checks.Clear();
        PhotoSaveText = "";
    }

    public async Task RunPhotosAsync(IReadOnlyList<string> files)
    {
        if (IsRunning || Board.IsRunning || files.Count == 0)
            return;
        if (_services.EngineLayout is not { } layout)
        {
            Error = "엔진이 없어 사진을 준비할 수 없어요. 홈에서 구성 요소를 설치해 주세요.";
            return;
        }
        Error = PhotoSaveText = "";
        var rows = await Task.Run(() => files.Select(f => new BoardPhoto { Path = f, Thumb = ImageLoader.Thumbnail(f, 168) }).ToList());
        foreach (var row in rows)
            Photos.Add(row);
        HasPhotos = true;
        SelectedPhoto ??= rows[0];

        var ortOnly = IsOrtOnlyTarget;
        if (ortOnly && !IsWayOrt)
        {
            Error = SplitNeedsOrtText;
            return;
        }
        _run = new CancellationTokenSource();
        var ct = _run.Token;
        var withOrt = IsWayOrt;                                    // the way of this run
        IsRunning = true;
        Board.BeginRun(RunLabel("사진"));
        _shell.BeginTask("보드에서 실행 중", $"사진 {files.Count}장");
        var cancelled = false;
        try
        {
            if (await PrepareTargetAsync(ct, withOrt) is not { } target)
            {
                _shell.EndTask("보드에서 실행하지 못했어요", "", StepState.Bad);
                return;
            }
            _names = target.Names;
            PcEstimateText = !withOrt && target.PcEstimateMs is { } pc ? $"PC 추정 {Ms(pc)} ms" : "";
            await Task.Run(() => AttachPcResults(rows), ct);
            rows[0].State = PhotoState.Running;
            rows[0].Badge = "실행 중";
            var runner = new BoardRunner(Board.Ssh!, layout);
            var summary = await runner.RunAsync(target.RemoteDir, Npu, target.Letterbox, files, null, 1,
                frame => _ui.Invoke(() => OnPhotoFrame(frame, rows)), ct: ct, ort: target.Ort, onReady: OnRunReady);
            // a model that runs only with ONNX Runtime has no 기본 run to compare with
            if (target.Ort is not null && !ortOnly)
                await CompareWithRunnerAsync(runner, target, files, rows, ct);
            _shell.EndTask("보드 실행 끝", $"사진 {summary.Frames}장 · 평균 {Ms(withOrt ? summary.AverageModelMs : summary.AverageNpuMs)} ms");
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            _shell.EndTask("보드 실행을 멈췄어요", "", StepState.Todo);
        }
        catch (BoardException ex)
        {
            Error = ex.Message;
            if (ex.Detail is { Length: > 0 } d)
                _shell.PostLog("보드: " + d.Trim());
            _shell.EndTask("보드에서 실행하지 못했어요", "", StepState.Bad);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException)
        {
            Error = "사진을 보드로 보내지 못했어요";
            _shell.PostLog("보드: " + ex.Message);
            _shell.EndTask("보드에서 실행하지 못했어요", "", StepState.Bad);
        }
        finally
        {
            foreach (var row in rows.Where(r => r.State is PhotoState.Todo or PhotoState.Running))
            {
                row.State = PhotoState.Failed;
                row.Badge = cancelled ? "멈춤" : "실패";
            }
            IsRunning = false;
            Board.EndRun();
            UpdateAverage();
            RefreshWay();
        }
    }

    /// <summary>
    /// The model is loaded on the board (called from the run's thread): what it gives for a frame, and for ONNX Runtime
    /// a line in the log and, when the app's program cannot read the outputs, the sentence that says so.
    /// </summary>
    private void OnRunReady(BoardRunSession session)
    {
        var (type, runtime, decode, npu) = (session.Type, session.Runtime, session.Decode, session.NpuOperatorMs);
        _ui.Invoke(() =>
        {
            _runType = type;
            if (runtime is null)
                return;
            WayHelp = type == "none" ? OrtHelp + " " + OrtTimesOnlyHelp : OrtHelp;
            _shell.PostLog($"보드: ONNX Runtime {runtime}으로 실행 · 출력 읽기 {decode ?? "없음"}" + (npu is { } ms ? $" · NPU 연산 {Ms(ms)} ms" : ""));
        });
    }

    /// <summary>
    /// After ONNX Runtime ran the pictures the app's runner runs the same ones, without showing them, so that "기본
    /// 실행과 비교" and "기본 실행 … ms" have their other side. One after the other: ONNX Runtime's program has ended
    /// by now. A runner that cannot run them costs only the comparison.
    /// </summary>
    private async Task CompareWithRunnerAsync(BoardRunner runner, BoardRunTarget target, IReadOnlyList<string> files, IReadOnlyList<BoardPhoto> rows,
        CancellationToken ct)
    {
        _shell.TaskDetail = "기본 실행으로도 돌려 비교하는 중";
        _basicType = "";
        try
        {
            await runner.RunAsync(target.RemoteDir, Npu, target.Letterbox, files, null, 1, frame => _ui.Invoke(() => OnBasicFrame(frame, rows)), ct: ct,
                onReady: session => _ui.Invoke(() => _basicType = session.Type));
        }
        catch (Exception ex) when (ex is BoardException or IOException or InvalidDataException or EndOfStreamException)
        {
            _shell.PostLog("보드: 기본 실행과 비교하지 못했어요 · " + ex.Message + (ex is BoardException { Detail: { Length: > 0 } d } ? " · " + d.Trim() : ""));
        }
    }

    private void OnBasicFrame(BoardRunFrame frame, IReadOnlyList<BoardPhoto> rows)
    {
        if (frame.Info.Index < 0 || frame.Info.Index >= rows.Count || frame.Result.Error is not null)
            return;
        var row = rows[frame.Info.Index];
        row.Basic = frame;
        if (ReferenceEquals(SelectedPhoto, row))
            ShowCompare(row);
        UpdateAverage();
    }

    private void OnPhotoFrame(BoardRunFrame frame, IReadOnlyList<BoardPhoto> rows)
    {
        if (frame.Info.Index < 0 || frame.Info.Index >= rows.Count)
            return;
        var row = rows[frame.Info.Index];
        if (frame.Result.Error is { } problem)
        {
            // the board could not run this picture and says why; the others go on
            row.State = PhotoState.Failed;
            row.Badge = "실패";
            _shell.PostLog($"보드: {Path.GetFileName(row.Path)} · {problem}");
        }
        else
        {
            row.Frame = frame;
            row.State = PhotoState.Done;
            row.Badge = frame.Result.ClassId is { } cls ? NameOf("class", cls)
                : frame.Result.RunMs is { } whole && _runType == "none" ? $"{whole.ToString("0", CultureInfo.InvariantCulture)} ms"
                : $"{frame.Boxes.Count}개";
        }
        if (frame.Info.Index + 1 < rows.Count && rows[frame.Info.Index + 1] is { State: PhotoState.Todo } next)
        {
            next.State = PhotoState.Running;
            next.Badge = "실행 중";
        }
        if (ReferenceEquals(SelectedPhoto, row))
            Ready = ShowPhotoAsync(row);
        UpdateAverage();
    }

    /// <summary>
    /// "보드 추론 시간 (평균)". The app's runner: the NPU's time, as before. ONNX Runtime: the model's whole run (the NPU
    /// and the CPU behind it) with its two parts, and next to it what the app's runner needed for the same pictures —
    /// its NPU time and its own work behind the NPU, so the two numbers stand for the same stretch.
    /// </summary>
    private void UpdateAverage()
    {
        var done = Photos.Where(p => p.Frame is not null).Select(p => p.Frame!.Result).ToList();
        HasAverage = done.Count > 0;
        if (done.Count == 0 || done.Any(r => r.RunMs is null))
        {
            AverageText = done.Count > 0 ? Ms(done.Average(r => r.NpuMs)) : "";
            HasParts = false;
            BasicTimeText = "";
            BasicTimeTip = null;
            return;
        }
        AverageText = Ms(done.Average(r => r.ModelMs));
        HasParts = done.All(r => r.CpuMs is not null);
        NpuPartText = Ms(done.Average(r => r.NpuMs)) + " ms";
        CpuPartText = Ms(done.Average(r => r.CpuMs ?? 0)) + " ms";
        var basic = Photos.Where(p => p.Frame is not null && p.Basic is not null).Select(p => p.Basic!.Result).ToList();
        BasicTimeText = basic.Count > 0 ? $"기본 실행 {Ms(basic.Average(r => r.ModelMs))} ms" : "";
        BasicTimeTip = basic.Count > 0 ? $"NPU {Ms(basic.Average(r => r.NpuMs))} ms + NPU 뒤 계산 {Ms(basic.Average(r => r.PostMs))} ms" : null;
    }

    private static string Ms(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);

    /// <summary>A frame's time on the picture: "NPU 9.5 ms"; ONNX Runtime "NPU 9.5 ms + CPU 32.7 ms", or the whole run when the board could not tell the two apart.</summary>
    private static string TimeOf(BoardFrameResult result) => result.RunMs is not { } whole
        ? $"NPU {Ms(result.NpuMs)} ms"
        : result.CpuMs is { } cpu ? $"NPU {Ms(result.NpuMs)} ms + CPU {Ms(cpu)} ms" : $"{Ms(whole)} ms";

    /// <summary>The PC's INT8 results for pictures that are the project's own check pictures.</summary>
    private void AttachPcResults(IReadOnlyList<BoardPhoto> rows)
    {
        if (_boardModel is not null || _shell.Project is not { } project || BuildPaths.For(_services.Projects, project) is not { } paths)
            return;
        var tests = _services.Data.TestImages(project).Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!rows.Any(r => tests.Contains(Path.GetFullPath(r.Path))))
            return;
        var results = ProjectBuilder.LoadResults(paths.Int8ResultDir)
            .GroupBy(r => Path.GetFileName(r.ResultDir), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
            if (tests.Contains(Path.GetFullPath(row.Path)) && results.TryGetValue(Path.GetFileNameWithoutExtension(row.Path), out var r))
                row.Pc = r.Parsed;
    }

    private async Task ShowPhotoAsync(BoardPhoto? photo)
    {
        if (photo is null)
        {
            Picture = null;
            Boxes = [];
            HasCompare = false;
            return;
        }
        var picture = await Task.Run(() => ImageLoader.Full(photo.Path));
        if (!ReferenceEquals(SelectedPhoto, photo))
            return;
        Picture = picture;
        if (photo.Frame is { } frame)
        {
            Boxes = frame.Boxes.Select(b => new BoxOverlay(b.X1, b.Y1, b.X2, b.Y2, $"{NameOf("obj", b.ClassNumber)} {b.Score * 100:0}%", ColorOf(b.ClassNumber))).ToList();
            PictureTag = frame.Result.ClassId is { } cls ? NameOf("class", cls) : "";
            HudTime = TimeOf(frame.Result);
        }
        else
        {
            Boxes = [];
            PictureTag = "";
            HudTime = "";
        }
        ShowCompare(photo);
    }

    private void ShowCompare(BoardPhoto photo)
    {
        CompareRows.Clear();
        if (photo.Frame is { Result.RunMs: not null } withOrt)
        {
            CompareWithBasic(withOrt, photo.Basic);
            return;
        }
        CompareTip = null;
        if (photo.Pc is not { Kind: SimResultKind.Detection } pc || photo.Frame is not { } frame)
        {
            HasCompare = false;
            return;
        }
        var used = new HashSet<Detection>();
        var same = true;
        foreach (var b in frame.Boxes.OrderByDescending(b => b.Score))
        {
            var match = pc.Detections.Where(d => !used.Contains(d) && d.ClassNumber == b.ClassNumber - 1)
                .Select(d => (d, iou: Iou(b, d))).Where(x => x.iou >= BoardCompare.MinOverlap).OrderByDescending(x => x.iou).Select(x => x.d).FirstOrDefault();
            if (match is not null)
            {
                used.Add(match);
                same &= Math.Abs(b.Score * 100 - match.ScorePercent) <= BoardCompare.MaxScorePoints;
            }
            else
            {
                same = false;
            }
            CompareRows.Add(new BoardCompareRow(Swatch(b.ClassNumber), NameOf("obj", b.ClassNumber), Percent(b.Score * 100),
                match is null ? "—" : Percent(match.ScorePercent)));
        }
        foreach (var d in pc.Detections.Where(d => !used.Contains(d)))
        {
            same = false;
            CompareRows.Add(new BoardCompareRow(Swatch(d.ClassNumber + 1), _names is null ? LabelNames.Display(d.Label) : NameOf("obj", d.ClassNumber + 1), "—", Percent(d.ScorePercent)));
        }
        HasCompare = CompareRows.Count > 0;
        CompareChip = same ? "같아요" : "조금 달라요";
        CompareKind = same ? ChipKind.Ok : ChipKind.Warn;
    }

    /// <summary>
    /// "기본 실행과 비교": what ONNX Runtime found in a picture against what the app's runner found in it. Boxes pair up
    /// by class and place (as against the PC's results), a classifier by the class each puts first. Nothing shows until
    /// the runner ran the picture, or when the program cannot read this model's outputs.
    /// </summary>
    private void CompareWithBasic(BoardRunFrame frame, BoardRunFrame? basic)
    {
        if (basic is null || _runType == "none" || _basicType == "none")
        {
            HasCompare = false;
            return;
        }
        var same = true;
        var boxes = true;
        if (frame.Result.ClassId is not null || basic.Result.ClassId is not null)
        {
            boxes = false;
            var (mine, other) = (frame.Result.ClassId, basic.Result.ClassId);
            same = mine == other;
            if (mine is { } a)
                CompareRows.Add(new BoardCompareRow(Swatch(a), NameOf("class", a), "1위", same ? "1위" : "—"));
            if (other is { } b && !same)
                CompareRows.Add(new BoardCompareRow(Swatch(b), NameOf("class", b), "—", "1위"));
        }
        else
        {
            var compared = BoardCompare.Boxes(frame.Boxes, basic.Boxes);
            same = compared.Same;
            foreach (var pair in compared.Pairs)
            {
                var shown = (pair.Mine ?? pair.Other)!;
                CompareRows.Add(new BoardCompareRow(Swatch(shown.ClassNumber), NameOf("obj", shown.ClassNumber),
                    pair.Mine is { } mine ? Percent(mine.Score * 100) : "—", pair.Other is { } other ? Percent(other.Score * 100) : "—"));
            }
        }
        HasCompare = CompareRows.Count > 0;
        CompareChip = same ? "같아요" : boxes ? "조금 달라요" : "달라요";
        CompareKind = same ? ChipKind.Ok : ChipKind.Warn;
        CompareTip = boxes
            ? "ONNX Runtime은 모델의 원래 계산을 CPU로 하고, 기본 실행은 툴킷의 후처리를 써요. 그래서 점수나 위치가 조금 다를 수 있어요."
            : null;
    }

    private static string Percent(double v) => v.ToString("0.0", CultureInfo.InvariantCulture) + "%";

    private static double Iou(BoardBox a, Detection b) => BoardCompare.Overlap(a, new BoardBox(b.X1, b.Y1, b.X2, b.Y2, a.ClassNumber, 0));

    /// <summary>"결과 저장": each picture with the boxes drawn in, and one CSV table of what the board found.</summary>
    [RelayCommand]
    private async Task SavePhotosAsync()
    {
        var done = Photos.Where(p => p.Frame is not null).ToList();
        if (done.Count == 0 || _services.Dialogs.PickFolder("결과를 저장할 폴더", ResultsFolder()) is not { } folder)
            return;
        var names = done.ToDictionary(p => p, p => p.Frame!.Boxes.Select(b => (b, name: NameOf("obj", b.ClassNumber), color: ColorOf(b.ClassNumber))).ToList());
        // a run with ONNX Runtime keeps its own files, next to the runner's when both are saved into one folder
        var whole = done.Any(p => p.Frame!.Result.RunMs is not null);
        var tag = whole ? "-ort" : "";
        var table = $"board-results{tag}.csv";
        var count = await Task.Run(() =>
        {
            var csv = new StringBuilder("file,class,name,score,x1,y1,x2,y2," + BoardVideoOutput.TimeHeader(whole) + "\n");
            var written = 0;
            foreach (var photo in done)
            {
                var frame = photo.Frame!;
                var ms = BoardVideoOutput.TimeColumns(frame.Result, whole);
                if (frame.Result.ClassId is { } cls)
                    csv.Append($"{Csv(photo.Name)},{cls},{Csv(NameOfSafe("class", cls))},,,,,,{ms}\n");
                else if (frame.Boxes.Count == 0)
                    csv.Append($"{Csv(photo.Name)},,,,,,,,{ms}\n");
                foreach (var (b, name, _) in names[photo])
                    csv.Append(string.Join(',', Csv(photo.Name), b.ClassNumber, Csv(name), b.Score.ToString("0.0000", CultureInfo.InvariantCulture),
                        F(b.X1), F(b.Y1), F(b.X2), F(b.Y2), ms)).Append('\n');
                if (ImageLoader.Full(photo.Path) is not { } picture)
                    continue;
                var boxes = names[photo].Select(x => new BoxOverlay(x.b.X1, x.b.Y1, x.b.X2, x.b.Y2, $"{x.name} {x.b.Score * 100:0}%", x.color)).ToList();
                var drawn = DetectionView.Render(picture, boxes);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(drawn));
                using var stream = File.Create(Path.Combine(folder, Path.GetFileNameWithoutExtension(photo.Path) + $".board{tag}.png"));
                encoder.Save(stream);
                written++;
            }
            File.WriteAllText(Path.Combine(folder, table), csv.ToString(), new UTF8Encoding(true));
            return written;
        });
        PhotoSaveText = $"사진 {count}장과 표({table})를 저장했어요";
        _services.Dialogs.ShowInExplorer(Path.Combine(folder, table));
    }

    private static string F(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);

    /// <summary>Where the save dialogs start: 내 문서\TOPST Toolkit\보드 결과 (made if it is missing).</summary>
    private string? ResultsFolder() => TopstToolkit.Core.Workspace.SaveFolders.Prepared(TopstToolkit.Core.Workspace.SaveFolders.BoardResults(_services.Settings.SaveRoot));

    private static string Csv(string text) => text.Contains(',') || text.Contains('"') ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;

    // ---------------------------------------------------------------- video
    [ObservableProperty] private bool _hasVideo;
    [ObservableProperty] private string _videoPath = "";
    [ObservableProperty] private string _videoTitle = "";
    [ObservableProperty] private string _videoCaption = "";
    [ObservableProperty] private bool _isEveryAll = true;
    [ObservableProperty] private bool _isEvery10;
    [ObservableProperty] private bool _isEvery5;
    [ObservableProperty] private BitmapSource? _videoFrame;
    [ObservableProperty] private IReadOnlyList<BoxOverlay> _videoBoxes = [];
    [ObservableProperty] private string _videoTag = "";
    [ObservableProperty] private string _hudFrame = "";
    [ObservableProperty] private string _hudVideoTime = "";
    [ObservableProperty] private string _hudCount = "";
    [ObservableProperty] private int _doneFrames;
    [ObservableProperty] private int _totalFrames;
    [ObservableProperty] private double _progressFraction;
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private string _speedText = "—";
    [ObservableProperty] private string _npuAverageText = "—";
    [ObservableProperty] private string _remainText = "—";
    [ObservableProperty] private string _temperatureText = "—";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveVideoResultCommand), nameof(TogglePlayCommand))]
    private bool _isVideoRunning;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveVideoResultCommand), nameof(TogglePlayCommand))]
    private bool _isVideoDone;

    [ObservableProperty] private int _frameIndex;
    [ObservableProperty] private int _frameMax;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private string _playTimeText = "";
    [ObservableProperty] private bool _saveVideo = true;
    [ObservableProperty] private bool _saveCsv = true;
    [ObservableProperty] private string _videoSaveText = "";

    partial void OnIsEveryAllChanged(bool value)
    {
        if (value) IsEvery10 = IsEvery5 = false;
    }

    partial void OnIsEvery10Changed(bool value)
    {
        if (value) IsEveryAll = IsEvery5 = false;
    }

    partial void OnIsEvery5Changed(bool value)
    {
        if (value) IsEveryAll = IsEvery10 = false;
    }

    [RelayCommand(CanExecute = nameof(CanPick))]
    private async Task PickVideoAsync()
    {
        if (_services.Dialogs.PickFile("영상 고르기", VideoFilter) is not { } file)
            return;
        await OpenVideoAsync(file);
    }

    /// <summary>Reads the video's size and length (nothing runs yet).</summary>
    public async Task OpenVideoAsync(string file)
    {
        if (_services.EngineLayout is not { } layout)
        {
            Error = "엔진이 없어 영상을 열 수 없어요. 홈에서 구성 요소를 설치해 주세요.";
            return;
        }
        Error = "";
        try
        {
            var info = await FrameSource.ProbeAsync(layout, file);
            _video = info;
            VideoPath = file;
            VideoTitle = Path.GetFileName(file);
            VideoCaption = Describe(info);
            HasVideo = true;
            ResetVideo();
            RunVideoCommand.NotifyCanExecuteChanged();
        }
        catch (InvalidDataException ex)
        {
            Error = ex.Message;
        }
    }

    /// <summary>"1920×1080 · 초당 30장 · 12초 · 360장".</summary>
    public static string Describe(VideoInfo v)
    {
        var parts = new List<string> { $"{v.Width}×{v.Height}", $"초당 {v.Fps.ToString("0.#", CultureInfo.InvariantCulture)}장" };
        if (v.Frames > 0 && v.Fps > 0)
            parts.Add(Clock(v.Frames / v.Fps, words: true));
        if (v.Frames > 0)
            parts.Add($"{v.Frames}장");
        return string.Join(" · ", parts);
    }

    /// <summary>"0:06", or "12초" / "2분 5초" in words.</summary>
    private static string Clock(double seconds, bool words = false)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        if (!words)
            return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : $"{(int)t.TotalMinutes}:{t.Seconds:00}";
        return t.TotalMinutes >= 1 ? (t.Seconds > 0 ? $"{(int)t.TotalMinutes}분 {t.Seconds}초" : $"{(int)t.TotalMinutes}분") : $"{Math.Max(1, (int)Math.Round(t.TotalSeconds))}초";
    }

    private void ResetVideo()
    {
        StopPlayer();
        lock (_videoFrames)
            _videoFrames.Clear();
        VideoFrame = null;
        VideoBoxes = [];
        VideoTag = HudFrame = HudVideoTime = HudCount = PlayTimeText = VideoSaveText = "";
        DoneFrames = TotalFrames = FrameIndex = FrameMax = 0;
        ProgressFraction = 0;
        ProgressText = "";
        SpeedText = NpuAverageText = RemainText = TemperatureText = "—";
        IsVideoDone = false;
    }

    private bool CanRunVideo() => HasVideo && !IsRunning;

    [RelayCommand(CanExecute = nameof(CanRunVideo))]
    private async Task RunVideoAsync()
    {
        if (_video is not { } video || IsRunning || Board.IsRunning || _services.EngineLayout is not { } layout)
            return;
        if (IsOrtOnlyTarget && !IsWayOrt)
        {
            Error = SplitNeedsOrtText;
            return;
        }
        Error = "";
        ResetVideo();
        var every = IsEveryAll ? 1 : Math.Max(1, (int)Math.Round(video.Fps / (IsEvery10 ? 10 : 5)));
        _videoEvery = every;
        var expected = video.Frames > 0 ? (video.Frames + every - 1) / every : 0;
        TotalFrames = expected;
        ProgressText = expected > 0 ? $"0 / {expected}장" : "";
        var stride = Math.Max(1, (int)Math.Ceiling(expected / (double)MaxPreviews));

        _run = new CancellationTokenSource();
        var ct = _run.Token;
        var withOrt = IsWayOrt;                                    // the way of this run
        IsRunning = IsVideoRunning = true;
        Board.BeginRun(RunLabel("영상"));
        TemperatureText = Board.RunStartTemperature is { } t0 ? $"{t0:0}°C" : "—";
        _shell.BeginTask("영상 실행 중", VideoTitle);
        try
        {
            if (await PrepareTargetAsync(ct, withOrt) is not { } target)
            {
                _shell.EndTask("보드에서 실행하지 못했어요", "", StepState.Bad);
                return;
            }
            _names = target.Names;
            var runner = new BoardRunner(Board.Ssh!, layout);
            var watch = Stopwatch.StartNew();
            var done = 0;
            var npuSum = 0.0;                                      // ONNX Runtime: the model's whole run ("추론 시간")
            var lastShown = TimeSpan.FromMinutes(-1);
            var summary = await runner.RunAsync(target.RemoteDir, Npu, target.Letterbox, null, VideoPath, every, frame =>
            {
                done++;
                npuSum += withOrt ? frame.Result.ModelMs : frame.Result.NpuMs;
                var keep = (done - 1) % stride == 0 ? frame : frame with { Preview = [] };
                lock (_videoFrames)
                    _videoFrames.Add(keep);
                // the screen follows at about 12 pictures a second, whatever the speed of the run
                var now = watch.Elapsed;
                BitmapSource? preview = null;
                if (now - lastShown >= TimeSpan.FromMilliseconds(80) && frame.Preview.Length > 0)
                {
                    lastShown = now;
                    preview = Decode(frame.Preview);
                }
                var count = done;
                var average = npuSum / done;
                _ui.BeginInvoke(() => OnVideoFrame(frame, preview, count, average, watch.Elapsed));
            }, ct: ct, ort: target.Ort, onReady: OnRunReady);
            await _ui.InvokeAsync(() => { }, DispatcherPriority.Background);
            lock (_videoFrames)
                FrameMax = Math.Max(0, _videoFrames.Count - 1);
            IsVideoDone = _videoFrames.Count > 0;
            FrameIndex = FrameMax;
            ShowVideoFrame(FrameIndex);
            ProgressFraction = 1;
            RemainText = "끝";
            _shell.EndTask("영상 실행 끝", $"{summary.Frames}장 · 평균 {Ms(withOrt ? summary.AverageModelMs : summary.AverageNpuMs)} ms");
        }
        catch (OperationCanceledException)
        {
            lock (_videoFrames)
                FrameMax = Math.Max(0, _videoFrames.Count - 1);
            IsVideoDone = _videoFrames.Count > 0;
            RemainText = "멈춤";
            _shell.EndTask("영상 실행을 멈췄어요", $"{DoneFrames}장까지", StepState.Todo);
        }
        catch (BoardException ex)
        {
            Error = ex.Message;
            if (ex.Detail is { Length: > 0 } d)
                _shell.PostLog("보드: " + d.Trim());
            _shell.EndTask("보드에서 실행하지 못했어요", "", StepState.Bad);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException)
        {
            Error = "영상을 보드로 보내지 못했어요";
            _shell.PostLog("보드: " + ex.Message);
            _shell.EndTask("보드에서 실행하지 못했어요", "", StepState.Bad);
        }
        finally
        {
            IsRunning = IsVideoRunning = false;
            Board.EndRun();
            RefreshWay();
        }
    }

    private void OnVideoFrame(BoardRunFrame frame, BitmapSource? preview, int done, double npuAverage, TimeSpan elapsed)
    {
        if (!IsVideoRunning)
            return;
        DoneFrames = done;
        ProgressFraction = TotalFrames > 0 ? Math.Min(1, done / (double)TotalFrames) : 0;
        ProgressText = TotalFrames > 0 ? $"{done} / {TotalFrames}장" : $"{done}장";
        var rate = done / Math.Max(elapsed.TotalSeconds, 1e-3);
        SpeedText = $"초당 {rate.ToString("0.0", CultureInfo.InvariantCulture)}장";
        NpuAverageText = $"평균 {npuAverage.ToString("0.0", CultureInfo.InvariantCulture)} ms";
        RemainText = TotalFrames > done && rate > 0 ? "약 " + Clock((TotalFrames - done) / rate, words: true) : "곧 끝나요";
        if (preview is not null)
            ShowFrame(frame, preview);
    }

    private void ShowFrame(BoardRunFrame frame, BitmapSource preview)
    {
        VideoFrame = preview;
        var scale = frame.Info.OriginalWidth > 0 ? preview.PixelWidth / (double)frame.Info.OriginalWidth : 1;
        VideoBoxes = frame.Boxes.Select(b => new BoxOverlay(b.X1 * scale, b.Y1 * scale, b.X2 * scale, b.Y2 * scale,
            $"{NameOf("obj", b.ClassNumber)} {b.Score * 100:0}%", ColorOf(b.ClassNumber))).ToList();
        VideoTag = frame.Result.ClassId is { } cls ? NameOf("class", cls) : "";
        HudFrame = _video is { Frames: > 0 } v ? $"{frame.Info.Index + 1} / {v.Frames}" : $"{frame.Info.Index + 1}";
        HudVideoTime = TimeOf(frame.Result);
        // nothing to count when the app's program cannot read what ONNX Runtime's model gives
        HudCount = frame.Result.ClassId is null && !(frame.Result.RunMs is not null && _runType == "none") ? $"검출 {frame.Boxes.Count}개" : "";
        PlayTimeText = _video is { Fps: > 0, Frames: > 0 } info ? $"{Clock(frame.Info.Seconds)} / {Clock(info.Frames / info.Fps)}" : Clock(frame.Info.Seconds);
    }

    partial void OnFrameIndexChanged(int value)
    {
        if (!IsVideoRunning)
            ShowVideoFrame(value);
    }

    /// <summary>After a run: the frame at <paramref name="index"/> with its boxes, on the nearest kept preview.</summary>
    private void ShowVideoFrame(int index)
    {
        BoardRunFrame? frame;
        BoardRunFrame? withPreview = null;
        lock (_videoFrames)
        {
            if (index < 0 || index >= _videoFrames.Count)
                return;
            frame = _videoFrames[index];
            for (var i = index; i >= 0 && withPreview is null; i--)
                if (_videoFrames[i].Preview.Length > 0)
                    withPreview = _videoFrames[i];
        }
        if (withPreview is null || Decode(withPreview.Preview) is not { } preview)
            return;
        ShowFrame(frame, preview);
    }

    private static BitmapSource? Decode(byte[] jpeg)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(jpeg);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    private bool CanBrowse() => IsVideoDone && !IsVideoRunning;

    [RelayCommand(CanExecute = nameof(CanBrowse))]
    private void TogglePlay()
    {
        if (IsPlaying)
        {
            StopPlayer();
            return;
        }
        if (FrameIndex >= FrameMax)
            FrameIndex = 0;
        var fps = _video is { Fps: > 0 } v ? v.Fps / _videoEvery : 10;
        _player = new DispatcherTimer(TimeSpan.FromMilliseconds(1000 / Math.Clamp(fps, 1, 30)), DispatcherPriority.Background, (_, _) =>
        {
            if (FrameIndex >= FrameMax)
                StopPlayer();
            else
                FrameIndex++;
        }, _ui);
        IsPlaying = true;
        _player.Start();
    }

    private void StopPlayer()
    {
        _player?.Stop();
        _player = null;
        IsPlaying = false;
    }

    /// <summary>"영상 저장": the video with the board's boxes drawn in (mp4) and the table (CSV), into a folder the user picks.</summary>
    [RelayCommand(CanExecute = nameof(CanBrowse))]
    private async Task SaveVideoResultAsync()
    {
        if (_services.EngineLayout is not { } layout || !HasVideo || (!SaveVideo && !SaveCsv))
            return;
        if (_services.Dialogs.PickFolder("결과를 저장할 폴더", ResultsFolder()) is not { } folder)
            return;
        List<BoardRunFrame> frames;
        lock (_videoFrames)
            frames = [.. _videoFrames];
        // a run with ONNX Runtime keeps its own files, next to the runner's when both are saved into one folder
        var stem = Path.GetFileNameWithoutExtension(VideoPath) + (frames.Any(f => f.Result.RunMs is not null) ? ".board-ort" : ".board");
        var saved = new List<string>();
        try
        {
            var work = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "topst-board", "video")).FullName;
            var results = Path.Combine(work, stem + ".jsonl");
            await Task.Run(() => BoardVideoOutput.WriteResults(results, frames));
            if (SaveCsv)
            {
                var csv = Path.Combine(folder, stem + ".csv");
                await Task.Run(() => BoardVideoOutput.WriteCsv(csv, frames, cls => NameOfSafe("obj", cls)));
                saved.Add(Path.GetFileName(csv));
            }
            if (SaveVideo)
            {
                var font = BoardVideoOutput.KoreanFont() ?? throw new IOException("한글 글꼴(맑은 고딕)을 찾지 못했어요");
                var labels = frames.SelectMany(f => f.Boxes).Select(b => b.ClassNumber).Distinct().ToDictionary(c => c, c => NameOfSafe("obj", c));
                var output = Path.Combine(folder, stem + ".mp4");
                _shell.BeginTask("결과 영상 만드는 중", VideoTitle);
                await BoardVideoOutput.WriteVideoAsync(layout, VideoPath, results, labels, font, output,
                    (done, total) => _ui.BeginInvoke(() =>
                    {
                        _shell.TaskProgress = total > 0 ? done / (double)total : 0;
                        _shell.TaskDetail = total > 0 ? $"{done} / {total}장" : "";
                    }));
                saved.Add(Path.GetFileName(output));
                _shell.EndTask("결과 영상을 저장했어요", Path.GetFileName(output));
                _services.Dialogs.ShowInExplorer(output);
            }
            VideoSaveText = "저장했어요 · " + string.Join(" · ", saved);
        }
        catch (IOException ex)
        {
            Error = ex.Message;
            _shell.EndTask("결과 영상을 만들지 못했어요", "", StepState.Bad);
        }
    }

    // ---------------------------------------------------------------- names and colours
    private string NameOf(string type, int number) => BoardProjects.NameOf(_names, type, number);

    private string NameOfSafe(string type, int number) => NameOf(type, number);

    private Color ColorOf(int classNumber)
    {
        if (!_colors.TryGetValue(classNumber, out var color))
            _colors[classNumber] = color = Palette[_colors.Count % Palette.Length];
        return color;
    }

    private Brush Swatch(int classNumber)
    {
        var brush = new SolidColorBrush(ColorOf(classNumber));
        brush.Freeze();
        return brush;
    }
}
