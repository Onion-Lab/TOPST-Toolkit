using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TopstToolkit.App.Controls;
using TopstToolkit.App.Services;
using TopstToolkit.Core.Board;
using TopstToolkit.Core.Export;
using TopstToolkit.Core.Pipeline;
using TopstToolkit.Core.Projects;
using TopstToolkit.Engine.Board;

namespace TopstToolkit.App.ViewModels;

/// <summary>The input or an output of an exported ONNX Runtime model, as "내 프로그램에서는 이렇게 써요" lists it.</summary>
/// <param name="Kind">입력 or 출력.</param>
/// <param name="Text">What it is in plain words.</param>
/// <param name="Detail">Type and shape, each with a leading " · ".</param>
public sealed record OrtIoRow(string Kind, string Name, string Text, string Detail);

/// <summary>
/// Step 7 "내보내기": writes what goes to the board, with a README, and the diagnostics package (design §5.6). The user
/// picks how the model is used there (design §11 "ONNX Runtime으로 쓰기"): the folder for <c>tcnnapp</c> and C programs,
/// the model for ONNX Runtime, or both. Layout-independent.
/// </summary>
public partial class ExportViewModel : ObservableObject, IPageViewModel
{
    private readonly AppServices _services;
    private readonly ShellViewModel _shell;
    private readonly ProjectFile _project;

    public ExportViewModel(AppServices services, ShellViewModel shell, ProjectFile project)
    {
        _services = services;
        _shell = shell;
        _project = project;
        // 내 문서\TOPST Toolkit\내보내기 unless the user exported somewhere else before (SaveFolders, 2026-11-25)
        Destination = services.Settings.ExportFolder ?? TopstToolkit.Core.Workspace.SaveFolders.Exports(services.Settings.SaveRoot);
        // what the connected board has of ONNX Runtime can change while this page shows (the board answers, the
        // connection ends). Weak: the connection lives as long as the window, this page only while its project is open
        System.Windows.WeakEventManager<BoardConnection, EventArgs>.AddHandler(shell.Board, nameof(BoardConnection.OrtChanged), OnBoardOrtChanged);
        // … and whether a board is connected at all ("보드로 보내기")
        System.ComponentModel.PropertyChangedEventManager.AddHandler(shell.Board, OnBoardPropertyChanged, string.Empty);
    }

    public ObservableCollection<FactRow> Contents { get; } = [];
    public ObservableCollection<FactRow> ResultFacts { get; } = [];
    public ObservableCollection<OrtIoRow> OrtIo { get; } = [];

    [ObservableProperty] private string _destination;
    [ObservableProperty] private bool _includeRuntime = true;
    [ObservableProperty] private bool _includeProject = true;
    [ObservableProperty] private bool _makeZip;

    // 보드에서 쓰는 방법: the folder only unless the user picks the other one as well (decided 2026-12-06)
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport), nameof(CanSend), nameof(WaysText), nameof(HasBothWays), nameof(ShowNetSoWarning))]
    private bool _withBoardFolder = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport), nameof(CanSend), nameof(WaysText), nameof(HasBothWays))]
    private bool _withOrtModel;

    /// <summary>Why this project has no form for ONNX Runtime; empty when it can be picked.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPickOrt))]
    private string _ortUnavailable = "";

    /// <summary>Why this project has no board folder (a model that runs only with ONNX Runtime); empty when it can be picked.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPickBoardFolder))]
    private string _boardFolderUnavailable = "";

    public bool CanPickBoardFolder => BoardFolderUnavailable.Length == 0;

    /// <summary>Next to "보드에서 쓰는 방법".</summary>
    [ObservableProperty] private string _waysCaption = "둘 다 골라도 돼요";

    /// <summary>
    /// The way picked on 1 모델 that the choices were last set from: they follow it when it changes (mockup-run-way ⑤,
    /// "1 모델에서 고른 실행 방법이 먼저 골라져 있어요"), not on every visit, so the user's own picks stay.
    /// </summary>
    private string? _defaultsWay;
    private bool _defaultsSet;

    /// <summary>"이 모델은 느려요" under the ONNX Runtime commands of a split model (mockup-run-way ⑤); empty otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSlow))]
    private string _slowText = "";

    public bool ShowSlow => IsOrtCommands && SlowText.Length > 0;

    [ObservableProperty] private string _ortModelName = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport), nameof(CanSend))]
    private string _problem = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport), nameof(CanSend))]
    private bool _isBusy;

    // "보드로 보내기" (the user's request of 2026-12-08): with a board connected, the folder the card shows goes to the
    // board in one click, where the card's scp line would put it (BoardSend)

    /// <summary>A board is connected: the card offers to send the folder there.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSend))]
    private bool _boardConnected;

    /// <summary>Next to [보드로 보내기]: what goes where.</summary>
    [ObservableProperty] private string _sendNote = "";

    /// <summary>Under it while it sends: how far.</summary>
    [ObservableProperty] private string _sendingText = "";

    /// <summary>After a send: "보냈어요 · /home/root/onnxruntime"; empty before, and again when something else is picked.</summary>
    [ObservableProperty] private string _sentText = "";
    [ObservableProperty] private string _sentDetail = "";

    /// <summary>Why the last send failed, under the button; empty otherwise.</summary>
    [ObservableProperty] private string _sendError = "";

    public bool CanSend => BoardConnected && CanExport;

    /// <summary>
    /// The folder on the board to unpack into; null for the home folder of the board's user, where the README's scp line
    /// puts it. Screen captures send under /tmp.
    /// </summary>
    internal string? SendInto { get; set; }

    /// <summary>The folder the card shows the commands of, the one [보드로 보내기] sends.</summary>
    private string SendFolderName => IsOrtCommands ? BoardPackager.OrtFolder : BoardFolderName;

    [ObservableProperty] private string _busyText = "";
    [ObservableProperty] private string _error = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BoardFolderText))]
    private string _boardFolderName = "";

    /// <summary>The project has the check picture's dump, so the package brings the picture along as input.</summary>
    private bool _hasDump;

    /// <summary>The commands of the way the "보드에서 실행하기" card shows.</summary>
    [ObservableProperty] private string _runCommands = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNetSoWarning))]
    private bool _hasNetSo;

    /// <summary>The card shows the commands for ONNX Runtime, not those of the folder.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBoardCommands), nameof(ShowNetSoWarning), nameof(ShowSlow))]
    private bool _isOrtCommands;

    [ObservableProperty] private bool _hasResult;
    [ObservableProperty] private string _resultPath = "";
    [ObservableProperty] private string _resultSummary = "";
    [ObservableProperty] private string _readmePath = "";
    [ObservableProperty] private string _diagnosticsPath = "";

    // "내 프로그램에서는 이렇게 써요", after an export with the model for ONNX Runtime
    [ObservableProperty] private bool _hasOrtResult;
    [ObservableProperty] private string _ortSnippet = "";
    [ObservableProperty] private string _ortInputHelp = "";

    public bool CanPickOrt => OrtUnavailable.Length == 0;
    /// <summary>The folder's name as a folder, for the card that stands for it.</summary>
    public string BoardFolderText => BoardFolderName.Length == 0 ? "" : BoardFolderName + System.IO.Path.DirectorySeparatorChar;
    public bool HasBothWays => WithBoardFolder && WithOrtModel;
    public bool CanExport => Problem.Length == 0 && !IsBusy && (WithBoardFolder || WithOrtModel);

    /// <summary>What the button will write, next to it.</summary>
    public string WaysText => (WithBoardFolder, WithOrtModel) switch
    {
        (true, true) => "보드 폴더 + ONNX Runtime용 모델",
        (true, false) => "보드 폴더",
        (false, true) => "ONNX Runtime용 모델",
        _ => "보드에서 쓰는 방법을 하나는 골라 주세요",
    };

    public bool IsBoardCommands
    {
        get => !IsOrtCommands;
        set { if (value) IsOrtCommands = false; }
    }

    public bool ShowNetSoWarning => WithBoardFolder && IsBoardCommands && !HasNetSo;

    // under the ONNX Runtime commands: what the connected board has of ONNX Runtime (mockup-onnxruntime ①). Without a
    // board, or until it answered, what any board needs
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBoardMissingOrt), nameof(IsBoardReadyForOrt))]
    private OrtBoardNoteKind _boardNoteKind;

    [ObservableProperty] private string _boardNoteText = OrtExample.BoardNeeds;

    /// <summary>The words after the sentence that lead to 보드 › 유틸리티; empty when there is nothing to install.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBoardNoteLink))]
    private string _boardNoteLink = OrtBoardNote.UtilitiesLink;

    public bool HasBoardNoteLink => BoardNoteLink.Length > 0;
    /// <summary>The line is a warning: nothing there, or an install the lines above do not run with.</summary>
    public bool IsBoardMissingOrt => BoardNoteKind is OrtBoardNoteKind.Missing or OrtBoardNoteKind.Outdated;
    public bool IsBoardReadyForOrt => BoardNoteKind == OrtBoardNoteKind.Ready;
    public string OrtExampleHelp => "예제는 같이 넣은 확인용 사진으로 돌아요. jpg · png 파일을 읽으려면 보드 › 유틸리티의 라이브러리에서 pillow를 넣으면 돼요.";

    /// <summary>Raised when an export finished, so that the page can bring the result into view (the button stays at the bottom).</summary>
    public event EventHandler? Exported;

    partial void OnWithBoardFolderChanged(bool value) => OnWaysChanged();
    partial void OnWithOrtModelChanged(bool value) => OnWaysChanged(ortPicked: value);

    partial void OnIsOrtCommandsChanged(bool value)
    {
        RefreshCommands();
        AskBoard();
        RefreshSend(keepSent: false);
    }

    private void OnBoardPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(BoardConnection.IsConnected) or nameof(BoardConnection.Name) or nameof(BoardConnection.Status))
            RefreshSend(keepSent: _shell.Board.IsConnected);
        // a board connected while the ONNX Runtime commands show: the line under them asks it what it has
        if (e.PropertyName == nameof(BoardConnection.IsConnected) && _shell.Board.IsConnected && ReferenceEquals(_shell.CurrentPage, this))
            AskBoard();
    }

    /// <summary>
    /// The button's line: which folder goes to which board, and where there. What was sent stays said while it is still
    /// true (the same folder, the board still connected).
    /// </summary>
    private void RefreshSend(bool keepSent = true)
    {
        var board = _shell.Board;
        BoardConnected = board.IsConnected && board.Ssh is not null;
        var into = SendInto ?? (board.Target?.User is null or "root" ? "/home/root" : "홈 폴더");
        SendNote = BoardConnected && SendFolderName.Length > 0
            ? $"내보낸 뒤 {SendFolderName} 폴더를 연결된 보드({board.Name})의 {into}에 보내요. 같은 이름의 파일은 덮어써요."
            : "";
        if (!keepSent || !BoardConnected)
            (SentText, SentDetail, SendError) = ("", "", "");
    }

    private void OnWaysChanged(bool ortPicked = false)
    {
        // the card follows the choice when only one way is left, and shows the model for ONNX Runtime when that was
        // just picked: what the connected board lacks for it is said there, before the export
        if (!WithOrtModel)
            IsOrtCommands = false;
        else if (!WithBoardFolder || ortPicked)
            IsOrtCommands = true;
        RefreshContents();
        RefreshCommands();
        RefreshSend();
    }

    private void OnBoardOrtChanged(object? sender, EventArgs e) => RefreshBoardNote();

    /// <summary>
    /// The line under the ONNX Runtime commands: what the connected board has of ONNX Runtime once it answered; until
    /// then (no board, not asked yet, no answer) what any board needs, as the README says it.
    /// </summary>
    private void RefreshBoardNote()
    {
        var board = _shell.Board;
        var note = OrtBoardNote.For(board.IsConnected ? board.Name : null, board.IsConnected ? board.Ort : null);
        (BoardNoteKind, BoardNoteText, BoardNoteLink) = (note.Kind, note.Text, note.Link);
    }

    /// <summary>
    /// Asks the connected board what it has of ONNX Runtime when nobody asked on this connection yet. Only when the
    /// user looks at the ONNX Runtime commands; one short connection that only reads. The line follows through
    /// <see cref="BoardConnection.OrtChanged"/>.
    /// </summary>
    private void AskBoard()
    {
        if (IsOrtCommands)
            _ = _shell.Board.ReadOrtAsync();
    }

    /// <summary>
    /// "보드 › 유틸리티에서 설치": the tab where ONNX Runtime is put on the board. Without a board the page shows how to
    /// connect first.
    /// </summary>
    [RelayCommand]
    private void OpenBoardUtilities()
    {
        _shell.NavigateTo("board");
        (_shell.CurrentPage as BoardViewModel)?.ShowUtilitiesTab();
    }

    public void OnShown()
    {
        Error = "";
        RefreshBoardNote();
        var problem = _services.Packager.Problem(_project);
        if (problem is null && _project.Headline.NeedsRebuild)
            problem = "설정이 바뀌었어요. 4 빌드를 다시 끝낸 뒤 내보내 주세요.";
        Problem = problem ?? "";

        var paths = BuildPaths.For(_services.Projects, _project);
        if (paths is null)
        {
            Contents.Clear();
            return;
        }
        BoardFolderName = System.IO.Path.GetFileName(paths.CodeDir);
        OrtModelName = OrtFiles.ModelName(paths.Stem);
        HasNetSo = System.IO.File.Exists(paths.NetSo);
        _hasDump = ProjectBuilder.FirstDumpOf(paths) is not null;
        OrtUnavailable =_project.Model?.Format != "onnx" ? OrtFiles.ProblemText("format")
            : _services.Engine is null ? "엔진이 설치되어 있어야 ONNX Runtime용 모델을 만들 수 있어요."
            : "";
        var model = _project.Model;
        var split = model is not null && RunWays.IsSplit(model);
        BoardFolderUnavailable = split ? "기본 방법으로 돌릴 수 없는 모델이라 만들지 않아요." : "";
        var way = RunWays.Of(model);
        if (!_defaultsSet || way != _defaultsWay)
        {
            (_defaultsSet, _defaultsWay) = (true, way);
            if (way == RunWays.Ort && CanPickOrt)
                (WithOrtModel, WithBoardFolder) = (true, false);
            else if (way == RunWays.Basic)
                (WithBoardFolder, WithOrtModel) = (true, false);
        }
        if (!CanPickBoardFolder)
            WithBoardFolder = false;
        if (!CanPickOrt)
            WithOrtModel = false;
        WaysCaption = model is not null && RunWays.Offered(model) ? "1 모델에서 고른 실행 방법이 먼저 골라져 있어요" : "둘 다 골라도 돼요";
        SlowText = split ? SlowLine(model!) : "";
        RefreshContents();
        RefreshCommands();
        RefreshSend();
        AskBoard();
    }

    /// <summary>
    /// "계산의 47 %를 보드의 CPU가 합니다. ONNX Runtime은 특성상 실행 시간을 미리 추정할 수 없어요." (mockup-run-way ⑤,
    /// without the time since the user's decision of 2026-12-08).
    /// </summary>
    private static string SlowLine(ProjectModel model)
    {
        var parts = new List<string>();
        parts.Add(model.Check?.Split?.NpuShare is { } share
            ? $"계산의 {100 - (int)Math.Round(share * 100)} %를 보드의 CPU가 합니다."
            : "나머지 계산을 보드의 CPU가 합니다.");
        parts.Add(RunWayTimes.NoEstimate);
        return string.Join(" ", parts);
    }

    private void RefreshContents()
    {
        Contents.Clear();
        if (BoardFolderName.Length == 0)
            return;
        // net.so built with the app's fast box maths says so, and brings the script that checks it on a board
        var postProcess = HasNetSo ? ProjectBuilder.BoardPostProcessOf(_project) : "toolkit";
        var fast = FastPostProcess.SourceOfKind(postProcess) is not null;
        var tail = postProcess == TailCode.Kind;
        var labels = _services.Packager.LabelsOf(_project) is not null;
        if (WithBoardFolder)
        {
            Contents.Add(new FactRow(BoardFolderName + "\\", "보드로 복사하는 폴더 — NPU 명령, 가중치, 컴파일 결과 전부"));
            Contents.Add(new FactRow("  net.so", !HasNetSo ? "없음 — 보드 도구가 없어요 (설정 › 구성 요소에서 설치)"
                : fast || tail ? "보드용 후처리 라이브러리 · " + FastPostProcess.Describe(postProcess) : "보드용 후처리 라이브러리"));
            if (_hasDump)
                Contents.Add(new FactRow("  sample\\input.ia.bin", "결과 확인용 사진의 NPU 입력"));
        }
        if (WithOrtModel)
        {
            Contents.Add(new FactRow(BoardPackager.OrtFolder + "\\", "ONNX Runtime으로 쓸 때 보드로 복사하는 폴더"));
            var ortFile = System.IO.Path.Combine(_services.Projects.FoldersOf(_project).OrtDir, OrtModelName);
            var ortSize = System.IO.File.Exists(ortFile)
                ? " · " + (new System.IO.FileInfo(ortFile).Length / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB" : "";
            Contents.Add(new FactRow("  " + OrtModelName, (_project.Model is { } m && RunWays.IsSplit(m)
                ? "ONNX Runtime용 모델 — NPU가 하는 앞부분과 CPU가 하는 나머지가 한 파일에"
                : "ONNX Runtime용 모델 — NPU가 하는 부분과 그 뒤 계산이 한 파일에") + ortSize));
            Contents.Add(new FactRow("  " + OrtExample.FileName, "확인용 사진을 넣고 결과를 출력하는 예제"));
            if (_hasDump)
            {
                Contents.Add(new FactRow("  " + OrtFiles.SampleInput, "결과 확인용 사진 — " + (PictureSize() is { } size ? size + " " : "") + "RGB 바이트"));
                Contents.Add(new FactRow("  " + OrtFiles.SampleOutput, "그 사진으로 PC가 계산한 출력 — 예제가 보드의 결과와 비교해요"));
            }
            if (labels && _project.Task == "class")
                Contents.Add(new FactRow("  " + OrtFiles.Labels, "클래스 이름 — 예제가 찾은 클래스의 이름을 찍어요"));
            else if (_project.Task != "class" && ModelBoxes.Of(_services.Projects, _project) is not null)
                Contents.Add(new FactRow("  " + OrtFiles.Labels, "클래스 이름 — 예제가 찾은 물체의 이름을 찍어요"));
        }
        Contents.Add(new FactRow("README.md", "보드로 복사하고 실행하는 방법, 고정된 값"));
        if (labels)
            Contents.Add(new FactRow("labels.txt", "클래스 이름"));
        if (WithBoardFolder && fast)
            Contents.Add(new FactRow("board-check\\", "보드에서 빠른 박스 계산과 툴킷 코드의 결과 · 시간을 비교하는 스크립트"));
        else if (WithBoardFolder && tail)
            Contents.Add(new FactRow("board-check\\", "보드에서 잘라낸 구간 코드의 결과를 PC 계산과 비교하는 스크립트와 그 입력"));
    }

    /// <summary>"640×640" from what the model step found about the model's input; null when it is not a plain picture size.</summary>
    private string? PictureSize() =>
        _project.Model?.Facts?.Inputs is [{ Shape: [_, _, var height, var width] }] && int.TryParse(height, out var h) && int.TryParse(width, out var w)
            ? $"{w}×{h}" : null;

    private void RefreshCommands()
    {
        if (BoardFolderName.Length == 0)
            return;
        RunCommands = IsOrtCommands
            ? $"scp -r {BoardPackager.OrtFolder}/ \\\n    root@<보드 IP>:/home/root\n\ncd {BoardPackager.OrtFolder}\npython3 {OrtExample.FileName}"
            : $"scp -r {BoardFolderName}/ \\\n    root@<보드 IP>:/home/root\n\ntcnnapp -n {BoardFolderName}/";
    }

    [RelayCommand]
    private void PickDestination()
    {
        if (_services.Dialogs.PickFolder("내보낼 위치 고르기", TopstToolkit.Core.Workspace.SaveFolders.Prepared(Destination) ?? Destination) is { } folder)
            Destination = folder;
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        if (!CanExport)
            return;
        IsBusy = true;
        Error = "";
        try
        {
            await ExportCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Writes the package, the model for ONNX Runtime anew first, and shows what it holds. Null when it could not
    /// (<see cref="Error"/> says why).
    /// </summary>
    private async Task<ExportResult?> ExportCoreAsync()
    {
        try
        {
            var options = new ExportOptions(Destination, IncludeRuntime, IncludeProject, MakeZip, WithBoardFolder, WithOrtModel);
            if (options.WithOrtModel)
            {
                // written anew every time, from what is built now (a few seconds)
                BusyText = "ONNX Runtime용 모델을 만드는 중입니다";
                var written = await new ProjectBuilder(_services.Engine!, _services.Projects).WriteOrtModelAsync(_project);
                if (!written.Success)
                {
                    Error = written.Problem + (options.WithBoardFolder ? " 보드 폴더만 내보내려면 ONNX Runtime용 모델을 끄고 다시 눌러 주세요." : "");
                    return null;
                }
            }
            BusyText = "파일을 복사하는 중입니다";
            var result = await Task.Run(() => _services.Packager.Export(_project, options));
            Show(result);
            _services.Settings.ExportFolder = Destination;
            try { _services.Settings.Save(); }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { /* remembering the folder is a convenience */ }
            _shell.OnProjectChanged();
            Exported?.Invoke(this, EventArgs.Empty);
            return result;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Error = "내보내지 못했어요. " + ex.Message;
            return null;
        }
    }

    /// <summary>
    /// [보드로 보내기]: exports as [내보내기] does (what goes is what is built now), then sends the folder the card shows to
    /// the connected board, where the card's scp line would put it (<see cref="BoardSend"/>). Finishes the way it started
    /// when the board went away meanwhile: the export stays on the PC.
    /// </summary>
    [RelayCommand]
    private async Task SendToBoardAsync()
    {
        if (!CanSend || _shell.Board.Ssh is not { } ssh)
            return;
        var ort = IsOrtCommands;
        var boardName = _shell.Board.Name;
        IsBusy = true;
        (Error, SendError, SentText, SentDetail) = ("", "", "", "");
        try
        {
            SendingText = "먼저 내보내는 중이에요";
            if (await ExportCoreAsync() is not { } result)
            {
                SendError = "내보내지 못해서 보내지 않았어요. 왼쪽에 까닭이 있어요.";
                return;
            }
            var folder = ort ? System.IO.Path.Combine(result.Root, BoardPackager.OrtFolder) : result.BoardFolder;
            if (folder is null || !System.IO.Directory.Exists(folder))
            {
                SendError = "보낼 폴더를 찾지 못했어요. 다시 눌러 주세요.";
                return;
            }
            BusyText = SendingText = "보드로 보내는 중이에요";
            var progress = new Progress<BoardSendProgress>(p =>
                BusyText = SendingText = p.Total > 0 ? $"보드로 보내는 중 · {Megabytes(p.Sent)} / {Megabytes(p.Total)}" : "보드로 보내는 중이에요");
            var sent = await BoardSend.SendAsync(ssh, folder, SendInto, progress);
            SentText = "보냈어요 · " + sent.RemoteDir;
            // the board said it has no ONNX Runtime, or an old one (the line above the button): the folder is there, but it
            // runs after the install
            SentDetail = $"파일 {sent.Files}개 · {Megabytes(sent.Bytes)} · " + (!ort ? "보드에서 위의 tcnnapp 줄을 실행하면 돼요"
                : BoardNoteKind == OrtBoardNoteKind.Missing ? "보드 › 유틸리티에서 ONNX Runtime을 설치한 뒤 위의 cd부터 실행하면 돼요"
                : BoardNoteKind == OrtBoardNoteKind.Outdated ? "보드 › 유틸리티에서 업데이트한 뒤 위의 cd부터 실행하면 돼요"
                : "보드에서 위의 cd부터 실행하면 돼요");
            _shell.PostLog($"보드로 보냈어요: {System.IO.Path.GetFileName(folder)} → {boardName}:{sent.RemoteDir} · 파일 {sent.Files}개 · {Megabytes(sent.Bytes)}");
        }
        catch (BoardException ex)
        {
            SendError = ex.Failure == BoardFailure.Command
                ? ex.Message + ". 내보낸 파일은 PC에 그대로 있어요."
                : ex.Message + ". 보드가 켜져 있고 연결돼 있는지 확인하고 다시 눌러 주세요. 내보낸 파일은 PC에 그대로 있어요.";
            if (ex.Detail is { Length: > 0 } detail)
                _shell.PostLog("보드: " + detail.Trim());
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            SendError = "보낼 파일을 이 PC에서 준비하지 못했어요. " + ex.Message;
        }
        finally
        {
            SendingText = "";
            IsBusy = false;
        }
    }

    private void Show(ExportResult result)
    {
        HasResult = true;
        ResultPath = result.Root;
        ReadmePath = result.ReadmePath;
        ResultSummary = $"파일 {result.FileCount}개 · {Megabytes(result.TotalBytes)}";
        ResultFacts.Clear();
        if (result.BoardFolder is { } board)
            ResultFacts.Add(new FactRow("보드 폴더", System.IO.Path.GetFileName(board) + (result.HasNetSo ? " · net.so 들어 있음" : " · net.so 없음 (README에 만드는 방법이 있어요)")));
        var samples = new List<string>();
        if (result.HasSampleInput)
            samples.Add("sample\\input.ia.bin");
        if (result.Ort is { } ort)
        {
            var folder = BoardPackager.OrtFolder + "\\";
            ResultFacts.Add(new FactRow("ONNX Runtime용 모델", folder + System.IO.Path.GetFileName(ort.Model) + " · " + Megabytes(ort.ModelBytes)));
            ResultFacts.Add(new FactRow("예제", folder + OrtExample.FileName));
            if (ort.HasSampleInput)
                samples.Add(folder + OrtFiles.SampleInput);
        }
        ResultFacts.Add(new FactRow("확인용 입력", samples.Count > 0 ? string.Join(" · ", samples) : "없음"));
        if (result.ZipPath is { } zip)
            ResultFacts.Add(new FactRow("zip 파일", System.IO.Path.GetFileName(zip)));
        ShowOrt(result.Ort);
    }

    /// <summary>What a program of the user needs to know about the exported model: the lines that open and run it, and what goes in and comes out.</summary>
    private void ShowOrt(OrtPackage? ort)
    {
        OrtIo.Clear();
        HasOrtResult = ort is { Report.Input.Shape.Count: 4 };
        if (!HasOrtResult)
            return;
        var report = ort!.Report;
        var input = report.Input!;
        OrtSnippet = OrtExample.Snippet(System.IO.Path.GetFileName(ort.Model), input.Name);
        OrtIo.Add(new OrtIoRow("입력", input.Name, "사진 바이트 그대로", $" · uint8 · {OrtExample.ShapeText(input.Shape)} · RGB"));
        foreach (var output in report.Outputs)
            OrtIo.Add(new OrtIoRow("출력", output.Name, "원래 모델과 같아요",
                string.Concat(new[] { output.Type, OrtExample.ShapeText(output.Shape) }.Where(t => t.Length > 0).Select(t => " · " + t))));
        OrtInputHelp = $"사진을 {input.Shape[2]}×{input.Shape[1]} 크기로 줄여 RGB 바이트로 넣으면 돼요. 정규화는 하지 않아요. 2 설정에서 정한 값이 모델에 들어 있어요.";
    }

    private static string Megabytes(long bytes) => (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB";

    [RelayCommand]
    private void CopySnippet()
    {
        try
        {
            System.Windows.Clipboard.SetText(OrtSnippet);
            _shell.PostLog("코드를 복사했어요.");
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // another program holds the clipboard; nothing is lost by trying again
        }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (ResultPath.Length > 0)
            _services.Dialogs.ShowInExplorer(ResultPath);
    }

    [RelayCommand]
    private void OpenReadme()
    {
        if (ReadmePath.Length > 0)
            _services.Dialogs.OpenWithShell(ReadmePath);
    }

    /// <summary>The logs and settings a developer needs to look into a problem. Never the model or the pictures.</summary>
    [RelayCommand]
    private async Task MakeDiagnosticsAsync()
    {
        if (ProjectStore.IsDraft(_project))
            return;
        try
        {
            var destination = Destination;
            DiagnosticsPath = await Task.Run(() => _services.Diagnostics.Create(_project, destination, AppServices.AppVersion));
            _services.Dialogs.ShowInExplorer(DiagnosticsPath);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            Error = "진단 패키지를 만들지 못했어요. " + ex.Message;
        }
    }

    [RelayCommand]
    private void GoToBuild() => _shell.NavigateTo("build");
}
