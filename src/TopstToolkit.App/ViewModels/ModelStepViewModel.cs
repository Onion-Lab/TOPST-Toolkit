using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TopstToolkit.App.Controls;
using TopstToolkit.App.Services;
using TopstToolkit.Core.Export;
using TopstToolkit.Core.Pipeline;
using TopstToolkit.Core.Presets;
using TopstToolkit.Core.Projects;
using TopstToolkit.Engine.Errors;
using TopstToolkit.Engine.Helpers;

namespace TopstToolkit.App.ViewModels;

/// <summary>How the check card draws the model as one strip from input to output.</summary>
public enum CheckStripMode
{
    /// <summary>No strip: nothing is known about where the layers are.</summary>
    None,
    /// <summary>Everything runs.</summary>
    Clean,
    /// <summary>Cut: the NPU part, the cut, the tail the board computes.</summary>
    Cut,
    /// <summary>A tail cannot run and the cut has not been chosen yet.</summary>
    Undecided,
    /// <summary>What cannot run sits in the middle: no cut helps.</summary>
    Blocked,
    /// <summary>What cannot run sits in the middle, and the rest runs on the board's CPU with ONNX Runtime (design §11).</summary>
    Split,
}

/// <summary>One of the three summary tiles of the check card.</summary>
public sealed record CheckTile(string Label, string Value, string Note, ChipKind Kind);

/// <summary>An operator (or layer) the NPU cannot run, for the list on the model step.</summary>
public sealed record CheckLayerRow(string Type, string Reason, string Tip);

/// <summary>A line of a fact card on the model step, with an optional smaller line under the value ("output0 · [1, 300, 6]").</summary>
public sealed record WayFact(string Label, string Value, string Sub = "", bool Strong = false);

/// <summary>
/// Step 1 "모델": bring a model file in, see what it is, get the settings filled in — and, check first (design §5.7),
/// see at once what the NPU cannot run and what is done about it. Layout-independent.
/// </summary>
public partial class ModelStepViewModel : ObservableObject, IPageViewModel
{
    private readonly AppServices _services;
    private readonly ShellViewModel _shell;
    private readonly ProjectFile _project;
    private readonly ModelImporter _importer;

    public ModelStepViewModel(AppServices services, ShellViewModel shell, ProjectFile project)
    {
        _services = services;
        _shell = shell;
        _project = project;
        _importer = new ModelImporter(services.Projects, services.Engine);
        WeakEventManager<BoardConnection, EventArgs>.AddHandler(shell.Board, nameof(BoardConnection.OrtChanged), OnBoardOrtChanged);
        Load(null);
    }

    public ObservableCollection<string> Notes { get; } = [];

    [ObservableProperty] private bool _hasModel;
    [ObservableProperty] private string _fileName = "";
    /// <summary>Where the model came from, as a tooltip on its name (the page shows no paths).</summary>
    [ObservableProperty] private string _fileOrigin = "";
    [ObservableProperty] private string _fileSummary = "";
    [ObservableProperty] private string _guessTitle = "";
    [ObservableProperty] private string _guessReason = "";
    /// <summary>Tone of the guidance box: Info, Warn or Bad.</summary>
    [ObservableProperty] private ChipKind _guessKind = ChipKind.Info;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _busyText = "모델을 살펴보는 중입니다. 몇 초 걸려요.";
    [ObservableProperty] private string _error = "";

    /// <summary>The model in the project is an exported YOLOv8 that was not prepared (brought in by an older version, or the engine was missing).</summary>
    [ObservableProperty] private bool _canPrepare;

    // ---- the check card
    public ObservableCollection<CheckTile> Tiles { get; } = [];
    public ObservableCollection<WayFact> After { get; } = [];
    public ObservableCollection<CheckLayerRow> BadLayers { get; } = [];

    [ObservableProperty] private string _stateChipText = "";
    [ObservableProperty] private ChipKind _stateChipKind = ChipKind.Muted;
    [ObservableProperty] private string _checkChipText = "";
    [ObservableProperty] private ChipKind _checkChipKind = ChipKind.Muted;
    [ObservableProperty] private string _checkCaption = "";
    [ObservableProperty] private CheckStripMode _stripMode;
    [ObservableProperty] private string _stripRunText = "";
    [ObservableProperty] private string _stripTailText = "";
    [ObservableProperty] private string _stripCutText = "";
    [ObservableProperty] private IReadOnlyList<double> _stripTicks = [];
    /// <summary>Shown instead of the strip when there is nothing to draw: the check failed, or was never run.</summary>
    [ObservableProperty] private string _checkMessageTitle = "";
    [ObservableProperty] private string _checkMessageDetail = "";
    [ObservableProperty] private bool _hasTiles;
    [ObservableProperty] private bool _hasAfter;
    [ObservableProperty] private bool _hasBadLayers;
    [ObservableProperty] private string _badLayersTitle = "";
    [ObservableProperty] private string _graphButtonText = "";
    [ObservableProperty] private bool _graphIsPrimary;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenGraphCommand))]
    private bool _canOpenGraph;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RecheckCommand))]
    private bool _canRecheck;

    [ObservableProperty] private string _recheckText = "다시 점검";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    private bool _canGoNext;

    [ObservableProperty] private string _nextText = "다음: 2 설정";
    [ObservableProperty] private string _nextNote = "";
    /// <summary>The model has to change before anything else: "다른 모델 가져오기" becomes the way forward.</summary>
    [ObservableProperty] private bool _suggestOtherModel;

    // which button of the card is the main one (a style cannot be swapped by a trigger, so each look is its own button)
    [ObservableProperty] private bool _showGraphPrimary;
    [ObservableProperty] private bool _showGraphSecondary;
    [ObservableProperty] private bool _showNextPrimary;
    [ObservableProperty] private bool _showNextSecondary;
    [ObservableProperty] private bool _showRecheck;
    /// <summary>The graph button in the title row of the check card, when the "실행 방법" card holds the way forward.</summary>
    [ObservableProperty] private bool _showTitleGraph;

    // ---- the "실행 방법" card (docs/mockups/mockup-run-way.html ① ~ ④): 기본 or ONNX Runtime
    public ObservableCollection<FactRow> BasicLines { get; } = [];
    public ObservableCollection<FactRow> OrtLines { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WaysVisible))]
    private bool _showWays;

    public bool WaysVisible => ShowWays && !IsBusy;
    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(WaysVisible));

    [ObservableProperty] private string _waysCaption = "";
    /// <summary>"언제든 바꿀 수 있어요 · …" when both ways run the model.</summary>
    [ObservableProperty] private string _waysNote = "";
    [ObservableProperty] private bool _isBasic;
    [ObservableProperty] private bool _isOrt;
    [ObservableProperty] private bool _canChooseBasic;
    [ObservableProperty] private string _basicBadge = "";
    [ObservableProperty] private ChipKind _basicBadgeKind = ChipKind.Ok;
    [ObservableProperty] private string _basicText = "";
    [ObservableProperty] private string _ortBadge = "";
    [ObservableProperty] private ChipKind _ortBadgeKind = ChipKind.Ok;
    [ObservableProperty] private string _ortText = "";
    /// <summary>The amber line of a split model's ONNX Runtime: how long a picture takes.</summary>
    [ObservableProperty] private string _ortSlowText = "";
    /// <summary>The app proposes ONNX Runtime for a split model and the user has not said yes yet (dashed border).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OrtTag))]
    private bool _ortIsOffer;

    /// <summary>"offer" for the choice style's dashed border.</summary>
    public string OrtTag => OrtIsOffer ? "offer" : "";
    /// <summary>[ONNX Runtime으로 진행] and [다른 모델 가져오기] instead of the way to 2 설정.</summary>
    [ObservableProperty] private bool _showAcceptOrt;
    [ObservableProperty] private string _waysNextNote = "";

    // ---- the right column, by way
    [ObservableProperty] private string _afterTitle = "잘라낸 부분";
    /// <summary>A split model before the yes: what ONNX Runtime would do.</summary>
    public ObservableCollection<WayFact> OrtFacts { get; } = [];
    /// <summary>A split model after the yes: what the next steps do differently.</summary>
    public ObservableCollection<FactRow> Changes { get; } = [];
    /// <summary>Why the recommended way: a sentence and, when the times are known, a small table.</summary>
    public ObservableCollection<FactRow> Compare { get; } = [];
    [ObservableProperty] private bool _hasOrtFacts;
    [ObservableProperty] private bool _hasChanges;
    [ObservableProperty] private bool _hasCompare;
    [ObservableProperty] private bool _hasCompareRows;
    [ObservableProperty] private string _compareTitle = "";
    [ObservableProperty] private string _compareText = "";
    [ObservableProperty] private string _compareNote = "";
    /// <summary>ONNX Runtime was picked where 기본 is much faster.</summary>
    [ObservableProperty] private string _slowTitle = "";
    [ObservableProperty] private string _slowText = "";

    // what the connected board has of ONNX Runtime, as on 7 내보내기 (mockup-run-way ② ④)
    [ObservableProperty] private bool _showBoardNote;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBoardMissingOrt), nameof(IsBoardReadyForOrt))]
    private OrtBoardNoteKind _boardNoteKind;

    [ObservableProperty] private string _boardNoteText = OrtExample.BoardNeeds;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBoardNoteLink))]
    private string _boardNoteLink = OrtBoardNote.UtilitiesLink;

    public bool HasBoardNoteLink => BoardNoteLink.Length > 0;
    public bool IsBoardMissingOrt => BoardNoteKind is OrtBoardNoteKind.Missing or OrtBoardNoteKind.Outdated;
    public bool IsBoardReadyForOrt => BoardNoteKind == OrtBoardNoteKind.Ready;

    /// <summary>While the card itself sets the two choices, a change is not the user's pick.</summary>
    private bool _settingWay;

    public void OnShown() => Load(null); // the cut may have been changed on the graph meanwhile

    [RelayCommand]
    private async Task PickAsync()
    {
        if (_services.Dialogs.PickModelFile() is { } path)
            await ImportAsync(path);
    }

    /// <summary>Copies the file into the project, inspects and checks it, and fills the settings from the guessed family.</summary>
    public async Task ImportAsync(string path)
    {
        if (IsBusy || _shell.IsBusy)
            return;
        Error = "";
        if (ModelImporter.FormatOf(path) is null)
        {
            Error = "지원하지 않는 모델 형식이에요. .onnx, .tflite, .cfg, .enlight 파일을 골라 주세요.";
            return;
        }
        if (_project.Headline.IsBuilt && !_services.Dialogs.Confirm(new ConfirmRequest("모델을 바꿀까요?", "지금까지의 빌드 결과는 쓸 수 없게 돼요. 바꾼 모델로 다시 빌드해 주세요.")
            {
                ConfirmText = "바꾸기",
                Glyph = IconGlyph.Warning,
                Facts = [new ConfirmFact("새 모델", System.IO.Path.GetFileName(path))],
            }))
            return;

        await RunAsync("모델 살펴보는 중", System.IO.Path.GetFileName(path), "모델을 가져오지 못했어요", async progress =>
        {
            _services.Projects.Materialize(_project); // a new project gets its folder with its first model
            return await _importer.ImportAsync(_project, path, default, progress);
        });
    }

    /// <summary>Brings the same model in again, which checks and prepares it: from the user's own file when it is still there, else from the copy in the project.</summary>
    [RelayCommand]
    private async Task PrepareAsync()
    {
        if (_project.Model is not { } model)
            return;
        var path = System.IO.File.Exists(model.Source) ? model.Source : _services.Projects.ToAbsolute(_project, model.Original ?? model.Staged);
        await ImportAsync(path);
    }

    /// <summary>
    /// Runs the check for the model the project already holds; the staged model and the settings stay, unless the check
    /// finds the model split: then its NPU part is cut right away (<see cref="ModelImporter.CheckAgainAsync"/>).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRecheck))]
    private async Task RecheckAsync()
    {
        if (_project.Model is null || IsBusy || _shell.IsBusy)
            return;
        await RunAsync("모델 점검 중", FileName, "점검하지 못했어요", async progress =>
        {
            var result = await _importer.CheckAgainAsync(_project, default, progress);
            return result.Cut is null ? null : result; // without a cut the card shows what the check found, as before
        });
    }

    [RelayCommand(CanExecute = nameof(CanOpenGraph))]
    private void OpenGraph() => _shell.ShowCutGraph();

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void Next() => _shell.NavigateTo("config");

    /// <summary>
    /// "ONNX Runtime으로 진행": the yes to running a split model with ONNX Runtime. A model the check found split after it
    /// came in whole gets its NPU part cut first, as a model that comes in split does (<see cref="RunWays.NeedsSplitCut"/>).
    /// </summary>
    [RelayCommand]
    private async Task AcceptOrtAsync()
    {
        if (_project.Model is not { } model || !RunWays.NeedsSplitCut(model))
        {
            Choose(RunWays.Ort);
            return;
        }
        if (IsBusy || _shell.IsBusy)
            return;
        await RunAsync("NPU 부분 떼어 내는 중", FileName, "NPU 부분을 떼어 내지 못했어요", async progress =>
        {
            var result = await _importer.CutSplitAsync(_project, default, progress);
            _project.Model!.RunWay = RunWays.Ort;
            _services.Projects.Save(_project);
            return result;
        });
    }

    partial void OnIsBasicChanged(bool value)
    {
        if (value && !_settingWay)
            Choose(RunWays.Basic);
    }

    partial void OnIsOrtChanged(bool value)
    {
        if (!value || _settingWay)
            return;
        if (_project.Model is { } model && RunWays.NeedsSplitCut(model))
            AcceptOrtCommand.Execute(null); // the NPU part is cut first
        else
            Choose(RunWays.Ort);
    }

    /// <summary>
    /// Keeps the way the user picked. Nothing is built again for it: the NPU part stays, and a build that has run makes the
    /// ONNX Runtime form only when it is not there yet (design §11).
    /// </summary>
    private void Choose(string way)
    {
        if (_project.Model is not { } model || IsBusy || _shell.IsBusy
            || !(way == RunWays.Ort ? RunWays.CanOrt(model) : RunWays.CanBasic(model)))
        {
            LoadWaysAgain();
            return;
        }
        if (model.RunWay == way && RunWays.Of(model) == way)
            return;
        model.RunWay = way;
        var ortMade = _project.Steps.TryGetValue(ProjectBuilder.OrtStep, out var made) && made.Status == "done";
        if (way == RunWays.Ort && _project.Headline.IsBuilt && !ortMade)
        {
            _shell.MarkSettingsChanged(); // saves
        }
        else
        {
            if (!ProjectStore.IsDraft(_project))
                _services.Projects.Save(_project);
            _shell.OnProjectChanged();
        }
        Load(null);
    }

    /// <summary>A pick that could not be kept: the card shows the way the project has again.</summary>
    private void LoadWaysAgain()
    {
        var way = RunWays.Of(_project.Model);
        _settingWay = true;
        (IsBasic, IsOrt) = (way == RunWays.Basic, way == RunWays.Ort);
        _settingWay = false;
    }

    /// <summary>"보드 › 유틸리티에서 설치": the tab where ONNX Runtime is put on the board.</summary>
    [RelayCommand]
    private void OpenBoardUtilities()
    {
        _shell.NavigateTo("board");
        (_shell.CurrentPage as BoardViewModel)?.ShowUtilitiesTab();
    }

    private void OnBoardOrtChanged(object? sender, EventArgs e) => RefreshBoardNote();

    private void RefreshBoardNote()
    {
        if (!ShowBoardNote)
            return;
        var board = _shell.Board;
        var note = OrtBoardNote.For(board.IsConnected ? board.Name : null, board.IsConnected ? board.Ort : null);
        (BoardNoteKind, BoardNoteText, BoardNoteLink) = (note.Kind, note.Text, note.Link);
    }

    private async Task RunAsync(string title, string detail, string failedTitle, Func<ImportProgress, Task<ModelImportResult?>> work)
    {
        IsBusy = true;
        BusyText = "모델을 살펴보는 중입니다. 몇 초 걸려요.";
        _shell.ClearLog();
        _shell.BeginTask(title, detail);
        var progress = new ImportProgress(
            stage => OnUi(() => { BusyText = stage + "입니다…"; _shell.TaskTitle = stage; }),
            e =>
            {
                if (e is TopstToolkit.Engine.Parsing.OutputLineEvent line && line.Text.Trim().Length > 0)
                    _shell.PostLog(line.Text.TrimEnd(), line.IsUpdate);
            });
        try
        {
            var result = await Task.Run(() => work(progress));
            Load(result);
            _shell.EndTask("준비됨");
        }
        catch (Exception ex) when (ex is NotSupportedException or System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Error = ex.Message;
            Load(null);
            _shell.EndTask(failedTitle, "", StepState.Bad);
        }
        finally
        {
            IsBusy = false;
            _shell.OnProjectChanged();
        }
    }

    private void Load(ModelImportResult? import)
    {
        Notes.Clear();
        var model = _project.Model;
        HasModel = model is not null;
        if (model is null)
        {
            LoadCheck(null, null);
            return;
        }

        // the card names the model as the user knows it; the copies inside the project (the cut model, the grid file)
        // are the app's business and are not shown (user feedback 2026-11-23)
        FileName = ShellViewModel.ModelTitle(_project);
        FileOrigin = _project.Zoo is not null ? "모델 모음에서 받음" : "가져온 파일: " + model.Source;

        // the card names the file the user brought in, so it gives that file's size (the staged model may be a cut copy)
        var size = model.SizeBytes;
        if (model.Original is not null && !ProjectStore.IsDraft(_project))
        {
            var broughtIn = new System.IO.FileInfo(_services.Projects.ToAbsolute(_project, model.Original));
            if (broughtIn.Exists)
                size = broughtIn.Length;
        }
        // one line says what the model is; tensor names and shapes are not shown (user feedback 2026-11-23: a beginner's
        // tool shows nothing that only confuses — the check card says whether it runs)
        var summary = new List<string> { (size / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB", FormatName(model.Format) };
        if (model.Facts is { } facts)
        {
            if (ShellViewModel.InputSizeOf(facts) is { } inputSize) summary.Add("입력 " + inputSize);
            if (facts.ParameterCount > 0) summary.Add("파라미터 " + (facts.ParameterCount / 1e6).ToString("0.0", CultureInfo.InvariantCulture) + " M");
        }
        if (model.Check is { Ops: > 0 } counted) summary.Add($"연산 {counted.Ops:N0}개");
        FileSummary = string.Join(" · ", summary);

        var preset = PresetCatalog.Find(_project.Preset);
        var guess = import?.Guess ?? PresetGuesser.Guess(model.Format, model.Facts);
        CanPrepare = guess.RawExport == "yolo-v8" && model.Prepared is null && model.Check is null && _services.Engine is not null;
        GuessKind = ChipKind.Info;
        GuessTitle = preset is null || preset.Task == "unknown" ? "종류를 정하지 못했어요"
            : $"{PresetCatalog.DescribeKind(_project.Task, _project.Preset)} 모델로 보여요";
        GuessReason = guess.PresetId == _project.Preset || guess.RawExport is not null ? guess.Reason : $"프리셋 \"{preset?.DisplayName}\"의 값으로 설정을 채웠어요.";
        if (CanPrepare)
            (GuessTitle, GuessKind) = ("준비가 필요한 YOLO 모델이에요", ChipKind.Warn);

        var graph = import?.Graph ?? _importer.ReadSavedGraph(_project);
        LoadCheck(model, graph);

        // what the check already says in full is not repeated as a note
        var checkedOnGraph = model.Check is { Outcome: "clean" or "tail" or "blocked" };
        // and settings are not the question while the model itself cannot go on, nor for a split model: ONNX Runtime
        // gives its own outputs whatever kind it is
        var guessNotes = model.IsBlocked || RunWays.IsSplit(model) || !(guess.PresetId == _project.Preset || guess.RawExport is not null) ? [] : guess.Notes;
        foreach (var note in guessNotes.Concat(import?.Problems ?? []))
            if (!(checkedOnGraph && PresetGuesser.IsAboutBoxMathsInside(note)))
                Notes.Add(note);
    }

    /// <summary>Fills the check card and the guidance that depends on it.</summary>
    private void LoadCheck(ProjectModel? model, ModelGraphReport? graph)
    {
        Tiles.Clear();
        After.Clear();
        BadLayers.Clear();
        (StripMode, StripRunText, StripTailText, StripCutText) = (CheckStripMode.None, "", "", "");
        StripTicks = [];
        (CheckMessageTitle, CheckMessageDetail, CheckCaption, NextNote) = ("", "", "", "");
        (StateChipText, CheckChipText) = ("", "");
        (CanOpenGraph, GraphIsPrimary, GraphButtonText) = (false, false, "그래프 보기");
        (CanRecheck, RecheckText, SuggestOtherModel) = (false, "다시 점검", false);
        CanGoNext = model is not null;
        NextText = "다음: 2 설정";
        ClearWays();
        if (model is null)
        {
            (HasTiles, HasAfter, HasBadLayers) = (false, false, false);
            UpdateButtons();
            return;
        }

        var engine = _services.Engine is not null;
        var check = model.Check;
        var cut = model.Cut;
        var hasGraph = model.Format == "onnx" && (graph is not null || engine);
        CanRecheck = engine;

        if (check is null)
        {
            // a project from before the check existed, or brought in without an engine
            (CheckChipText, CheckChipKind) = ("점검 전", ChipKind.Muted);
            CheckMessageTitle = engine ? "이 모델은 아직 점검하지 않았어요" : "엔진이 아직 설치되지 않아 점검하지 못했어요";
            CheckMessageDetail = engine
                ? "점검하면 NPU가 실행하지 못하는 연산이 있는지, 있다면 어디서 잘라야 하는지 알려 드립니다. 몇 초 걸려요."
                : "프로그램을 다시 설치하면 점검할 수 있습니다. 빌드도 엔진이 있어야 합니다.";
            RecheckText = "지금 점검하기";
            FinishLists(model, check, graph);
            return;
        }

        CheckCaption = check.ElapsedSec > 0
            ? $"점검 {check.ElapsedSec.ToString("0.#", CultureInfo.InvariantCulture)}초" + (check.TotalLayers > 0 ? $" · 레이어 {check.TotalLayers:N0}개" : "")
            : "";
        var bad = check.Layers.Count;
        var ops = check.Ops;
        var effect = graph is null ? null : Effect(graph, cut?.Nodes ?? check.Proposal?.Nodes ?? []);
        IReadOnlyList<double> ticks = graph is null || effect is null ? [] : Ticks(graph, effect, cut is not null || check.Outcome == "tail");

        switch (check.Outcome)
        {
            case "clean":
                (StateChipText, StateChipKind) = ("점검 끝남", ChipKind.Ok);
                (CheckChipText, CheckChipKind) = ("모두 실행됩니다", ChipKind.Ok);
                if (cut is null)
                {
                    StripMode = CheckStripMode.Clean;
                    StripRunText = ops > 0 ? $"NPU가 실행 · 연산 {ops:N0}개" : $"NPU가 실행 · 레이어 {check.TotalLayers:N0}개";
                    Tiles.Add(new CheckTile("NPU가 못 하는 연산", "없음", check.TotalLayers > 0 ? $"레이어 {check.TotalLayers:N0}개 모두 실행됩니다" : "", ChipKind.Ok));
                    Tiles.Add(new CheckTile("자르는 곳", "필요 없음", "모델을 그대로 씁니다", ChipKind.Muted));
                    Tiles.Add(new CheckTile("남는 문제", "없음", "바로 설정으로 가면 됩니다", ChipKind.Ok));
                }
                else
                {
                    FillCut(cut, ticks, "실행 못 하는 연산은 없지만 직접 잘랐어요", 0, effect);
                }
                (CanOpenGraph, GraphButtonText) = (hasGraph, cut is null ? "그래프 보기" : "그래프에서 자를 곳 보기");
                break;

            case "tail" when cut is not null:
                (StateChipText, StateChipKind) = ("점검 끝남", ChipKind.Ok);
                (CheckChipText, CheckChipKind) = ("자르면 모두 실행됩니다", ChipKind.Ok);
                FillCut(cut, ticks, "모두 끝부분에 있어요", bad, effect);
                (CanOpenGraph, GraphIsPrimary, GraphButtonText) = (hasGraph, true, "그래프에서 자를 곳 보기");
                NextText = "이대로 다음: 2 설정";
                NextNote = "자를 곳은 언제든 그래프에서 바꿀 수 있습니다";
                break;

            case "tail":
                (StateChipText, StateChipKind) = ("자를 곳을 정해야 해요", ChipKind.Warn);
                (CheckChipText, CheckChipKind) = ("이대로는 변환되지 않습니다", ChipKind.Bad);
                StripMode = CheckStripMode.Undecided;
                StripRunText = "앞부분 · NPU가 실행할 수 있어요";
                StripTailText = "끝부분";
                StripCutText = "자를 곳 미정";
                StripTicks = ticks;
                Tiles.Add(new CheckTile("NPU가 못 하는 연산", $"{bad}개", "모두 끝부분에 있어요", ChipKind.Bad));
                Tiles.Add(new CheckTile("자르는 곳", "정해야 해요", "앱이 아는 계열이 아니에요", ChipKind.Warn));
                Tiles.Add(new CheckTile("자른 뒤 남는 문제", "고르면 알려 드려요", "고르는 즉시 다시 판정합니다", ChipKind.Muted));
                (CanOpenGraph, GraphIsPrimary, GraphButtonText) = (hasGraph, true, "그래프에서 자를 곳 고르기");
                CanGoNext = false;
                NextNote = "자를 곳을 정해야 다음으로 갈 수 있습니다";
                (GuessKind, GuessTitle) = (ChipKind.Warn, "어떤 방식의 모델인지 알아보지 못했어요");
                GuessReason = "SSD나 YOLO처럼 아는 계열이면 자를 곳을 앱이 고릅니다. 이 모델은 그래프에서 직접 골라 주세요. 빨간 연산의 바로 앞이 후보입니다.";
                break;

            case "blocked":
                (StateChipText, StateChipKind) = ("NPU에 맞지 않는 구조", ChipKind.Bad);
                (CheckChipText, CheckChipKind) = ("잘라서 해결할 수 없습니다", ChipKind.Bad);
                StripMode = CheckStripMode.Blocked;
                StripRunText = "앞부분";
                StripTailText = check.BlockedOps > 0 ? $"실행 못 하는 연산과 그 뒤 {check.BlockedOps:N0}개" : "실행 못 하는 연산";
                StripTicks = ticks;
                Tiles.Add(new CheckTile("NPU가 못 하는 연산", $"{bad}개", check.BlockedReason == "front" ? "모델의 맨 앞에 있어요" : "모델 중간에 있어요", ChipKind.Bad));
                Tiles.Add(new CheckTile("자르는 곳", "자를 수 없어요", check.BlockedReason == "front" ? "앞에 남길 부분이 없어요" : "그 뒤에 학습된 층이 있어요", ChipKind.Bad));
                Tiles.Add(new CheckTile("할 수 있는 일", "다른 모델", "YOLOv8 · SSD 같은 모델", ChipKind.Muted));
                (CanOpenGraph, GraphIsPrimary, GraphButtonText) = (hasGraph, true, "그래프에서 이유 보기");
                CanGoNext = false;
                SuggestOtherModel = true;
                NextNote = "이 모델로는 다음 단계로 갈 수 없습니다";
                (GuessKind, GuessTitle) = (ChipKind.Bad, "이 모델은 NPU에 맞지 않아요");
                GuessReason = check.BlockedReason == "front"
                    ? "NPU가 실행하지 못하는 연산이 모델의 맨 앞에 있어서, 잘라도 NPU에 남는 부분이 없습니다."
                    : "잘라낼 수 있는 것은 끝부분의 계산뿐입니다. 이 모델은 실행하지 못하는 연산이 중간에 있고 그 뒤에 모델의 학습된 부분이 이어져서, 자르면 그 부분이 통째로 사라집니다.";
                break;

            case "split":
            {
                // what cannot run sits in the middle: the NPU runs the front, ONNX Runtime the rest (mockup-run-way ③ ④)
                var facts = check.Split;
                var accepted = RunWays.Of(model) == RunWays.Ort;
                var npuOps = facts?.NpuOps ?? cut?.KeptOps ?? 0;
                var cpuOps = facts?.CpuOps ?? cut?.CpuOps ?? 0;
                (StateChipText, StateChipKind) = accepted ? ("점검 끝남", ChipKind.Ok) : ("실행 방법을 정해야 해요", ChipKind.Warn);
                (CheckChipText, CheckChipKind) = accepted ? ("앞부분은 NPU · 나머지는 CPU", ChipKind.Ok) : ("NPU는 앞부분만 실행할 수 있어요", ChipKind.Warn);
                StripMode = CheckStripMode.Split;
                StripRunText = $"NPU가 실행 · 연산 {npuOps:N0}개";
                StripTailText = $"CPU가 계산 · 연산 {cpuOps:N0}개";
                StripCutText = $"나뉘는 곳 {facts?.Handovers ?? cut?.Nodes.Count ?? 0}개";
                StripTicks = facts?.Ticks ?? [];
                var npuShare = facts?.NpuShare is { } share ? (int)Math.Round(share * 100) : (int?)null;
                Tiles.Add(new CheckTile("NPU가 못 하는 연산", "중간에 있어요", BlockingNote(facts), ChipKind.Bad));
                Tiles.Add(new CheckTile("NPU가 맡는 부분", $"연산 {npuOps:N0}개", npuShare is { } n ? $"전체 계산의 {n} %" : "앞부분", ChipKind.Ok));
                Tiles.Add(new CheckTile("CPU가 맡는 부분", $"연산 {cpuOps:N0}개",
                    (npuShare is { } m ? $"전체 계산의 {100 - m} %" : "나머지") + (facts?.CpuHasLearned != false ? " · 학습된 층 포함" : ""), ChipKind.Warn));
                (CanOpenGraph, GraphButtonText) = (hasGraph, "그래프에서 나뉘는 곳 보기");
                CanGoNext = accepted;
                if (accepted)
                {
                    (GuessKind, GuessTitle) = (ChipKind.Info, "ONNX Runtime으로 실행하는 모델이에요");
                    GuessReason = $"앞부분(연산 {npuOps:N0}개)은 NPU가, 나머지({cpuOps:N0}개)는 ONNX Runtime이 보드의 CPU로 계산합니다. 출력은 원래 모델과 같아요.";
                }
                else
                {
                    (GuessKind, GuessTitle) = (ChipKind.Warn, "기본 방법으로는 돌릴 수 없는 모델이에요");
                    GuessReason = "NPU가 실행하지 못하는 연산이 끝부분이 아니라 모델 중간에 있어요. 그 뒤의 계산은 NPU가 이어받지 못합니다.";
                }
                break;
            }

            case "listed":
                (StateChipText, StateChipKind) = ("점검 끝남", ChipKind.Warn);
                (CheckChipText, CheckChipKind) = ("일부는 실행하지 못합니다", ChipKind.Warn);
                Tiles.Add(new CheckTile("NPU가 실행하지 못하는 레이어", $"{bad}개", check.TotalLayers > 0 ? $"전체 {check.TotalLayers:N0}개 가운데" : "", ChipKind.Bad));
                Tiles.Add(new CheckTile("자르는 곳", "4 빌드에서 정해요", model.Format == "onnx" ? "그래프에 위치를 놓지 못했어요" : "이 형식은 그래프를 그리지 못해요", ChipKind.Warn));
                Tiles.Add(new CheckTile("자른 뒤 남는 문제", "빌드에서 확인", "잘라낼 곳을 고르면 다시 검사합니다", ChipKind.Muted));
                NextNote = "모델 끝의 박스 계산이라면 4 빌드에서 잘라낼 곳을 고를 수 있습니다";
                break;

            default: // failed
                (StateChipText, StateChipKind) = ("점검하지 못했어요", ChipKind.Warn);
                (CheckChipText, CheckChipKind) = ("점검 실패", ChipKind.Warn);
                CheckMessageTitle = check.ErrorTitle ?? "점검하지 못했어요";
                CheckMessageDetail = (check.ErrorDetail ?? "") + (cut is not null
                    ? " 다만 아는 계열의 구조여서 헤드에서 잘라 두었고, 실제로 실행되는지는 빌드에서 다시 확인합니다."
                    : " 빌드에서 같은 문제가 날 수 있습니다. 아래 로그에서 내용을 볼 수 있어요.");
                (CanOpenGraph, GraphButtonText) = (hasGraph && cut is not null, "그래프에서 자를 곳 보기");
                break;
        }
        FinishLists(model, check, graph);
    }

    private void FillCut(ModelCut cut, IReadOnlyList<double> ticks, string badNote, int bad, CutEffect? effect)
    {
        var kept = cut.KeptOps > 0 ? cut.KeptOps : effect?.KeptOps ?? 0;
        var away = cut.AwayOps > 0 ? cut.AwayOps : effect?.AwayOps ?? 0;
        var tail = cut.Decoder is null ? "잘라낸 부분" : "박스 계산";
        StripMode = CheckStripMode.Cut;
        StripRunText = $"NPU가 실행 · 연산 {kept:N0}개";
        StripTailText = $"{tail} · {away:N0}개";
        StripCutText = $"자르는 곳 {cut.Nodes.Count}개";
        StripTicks = ticks;
        var family = cut.Decoder switch { "yolo-v8" => "YOLOv8의 헤드", "ssd" => "SSD의 출력", _ => "새 출력" };
        Tiles.Add(new CheckTile("NPU가 못 하는 연산", bad > 0 ? $"{bad}개" : "없음", badNote, bad > 0 ? ChipKind.Bad : ChipKind.Ok));
        Tiles.Add(new CheckTile("자르는 곳", cut.By == "user" ? "직접 골랐어요" : "앱이 골랐어요", $"{family} {cut.Nodes.Count}곳", ChipKind.Muted));
        Tiles.Add(new CheckTile("자른 뒤 남는 문제", "없음", $"남은 {kept:N0}개는 모두 실행됩니다", ChipKind.Ok));
    }

    /// <summary>The right column: what computes the cut-off part, and the operators that cannot run.</summary>
    private void FinishLists(ProjectModel model, ModelCheckRecord? check, ModelGraphReport? graph)
    {
        var cut = model.Cut;
        var split = RunWays.IsSplit(model);
        var way = RunWays.Of(model);
        if (cut is not null && !split)
        {
            // what computes the part that was cut off; the files that go with it (grid, anchor) are the app's business
            // and show only when one is missing (user feedback 2026-11-23)
            var convert = _project.Options.Convert;
            var ort = way == RunWays.Ort;
            var cCode = cut.Decoder is null && cut.BoardCodeGaps is not { Count: > 0 };
            if (ort)
            {
                After.Add(new WayFact("계산 방식", "모델의 원래 계산 그대로"));
                After.Add(new WayFact("계산하는 곳", "보드 CPU (ONNX Runtime)"));
                After.Add(new WayFact("출력", "원래 모델과 같아요", OutputText(model, graph)));
            }
            else
            {
                After.Add(new WayFact("계산 방식", cut.Decoder switch
                {
                    "yolo-v8" => "YOLOv8 박스 계산", "ssd" => "SSD 박스 계산", _ => cCode ? "모델의 원래 계산 (C 코드)" : "출력값 그대로",
                }));
                After.Add(new WayFact("계산하는 곳", cut.Decoder is null && !cCode ? "보드 (직접 작성)" : "보드 (앱이 코드를 넣음)"));
                if (cut.Decoder == "ssd" && convert.PostProcess is null)
                    After.Add(new WayFact("필요한 파일", "2 설정에서 넣어 주세요"));
                if (cut.Decoder is not null && convert.NumClass is { } classes)
                    After.Add(new WayFact("클래스", $"{classes}개"));
            }
            var where = ort ? "ONNX Runtime이 보드의 CPU로 계산합니다" : null;
            if (cut.Decoder is not null)
            {
                GuessReason = cut.Decoder == "yolo-v8"
                    ? $"Ultralytics에서 내보낸 원본이라 박스 계산이 모델 안에 들어 있어요. 그 부분(연산 {cut.AwayOps}개)은 {where ?? "NPU 대신 보드용 코드가 계산합니다"}."
                    : $"박스 계산이 모델 안에 들어 있어서 그 앞에서 잘랐어요. 잘라낸 부분(연산 {cut.AwayOps}개)은 {where ?? "보드용 코드가 대신 계산합니다"}.";
            }
            else
            {
                (GuessKind, GuessTitle) = (ChipKind.Info, "출력값을 그대로 내는 모델로 설정했어요");
                GuessReason = "자른 출력이 툴킷이 아는 박스 계산 방식(SSD, YOLO)과 맞지 않아 \"기타\"로 변환합니다. NPU는 자른 곳까지 계산하고, " + (ort
                    ? "그 뒤는 ONNX Runtime이 보드의 CPU로 계산합니다. 출력은 원래 모델과 같아요."
                    : cCode ? "그 뒤는 빌드할 때 앱이 C 코드로 옮겨 보드에 넣습니다. 옮기지 못하면 출력값만 나옵니다."
                    : "그 뒤는 보드에서 직접 작성해야 합니다.");
            }
        }
        else if (check is { Outcome: "tail" })
        {
            After.Add(new WayFact("계산 방식", "자를 곳을 고르면 정해짐"));
        }
        HasAfter = After.Count > 0;

        if (split)
        {
            // the operators that split the model, by type: the converter stops reading at the first one, so its own
            // list says little; the check found them on the graph
            foreach (var group in check?.Split?.Blocking ?? [])
                BadLayers.Add(new CheckLayerRow(group.Op, BlockingReason(group), ErrorClassifier.OriginOf(group.Op) ?? group.Op));
            BadLayersTitle = "실행하지 못하는 연산";
            HasBadLayers = BadLayers.Count > 0 && way != RunWays.Ort;
        }
        else
        {
            if (check is not null)
            {
                foreach (var layer in check.Layers)
                {
                    // the operator of the model file when it is known, the converter's layer otherwise
                    var name = graph?.Bad.FirstOrDefault(b => b.Layer == layer.Name)?.Op ?? layer.Type;
                    BadLayers.Add(new CheckLayerRow(name, LayerReasons.Explain(layer.Type, layer.Description), (layer.Node ?? layer.Name) + "\n" + layer.Description));
                }
            }
            // the list helps to decide; once a cut takes those operators away (the app's or the user's), the strip and the
            // tiles say enough, and the converter's reasons would only worry (user feedback 2026-11-23)
            var solved = cut is not null && check is { Outcome: "tail" or "clean" };
            HasBadLayers = BadLayers.Count > 0 && !solved;
            BadLayersTitle = $"실행하지 못하는 연산 {BadLayers.Count}개";
        }
        HasTiles = Tiles.Count > 0;
        LoadWays(model, check, graph);
        UpdateButtons();
    }

    private void ClearWays()
    {
        BasicLines.Clear();
        OrtLines.Clear();
        OrtFacts.Clear();
        Changes.Clear();
        Compare.Clear();
        (ShowWays, HasOrtFacts, HasChanges, HasCompare, HasCompareRows, ShowBoardNote, ShowAcceptOrt, OrtIsOffer) = (false, false, false, false, false, false, false, false);
        (WaysCaption, WaysNote, WaysNextNote, OrtSlowText, CompareTitle, CompareText, CompareNote, SlowTitle, SlowText) = ("", "", "", "", "", "", "", "", "");
        AfterTitle = "잘라낸 부분";
    }

    /// <summary>
    /// The "실행 방법" card and what the right column says about the way (docs/mockups/mockup-run-way.html): both ways
    /// with the recommended one first (①, ②), or ONNX Runtime proposed for a split model until the user says yes (③, ④).
    /// Only 기본 gets a time (an estimate; the NPU's own time is added once a build measured it): ONNX Runtime's time on
    /// the board cannot be estimated, so its side says so instead (<see cref="RunWayTimes.NoEstimate"/>, the user's
    /// decision of 2026-12-08).
    /// </summary>
    private void LoadWays(ProjectModel model, ModelCheckRecord? check, ModelGraphReport? graph)
    {
        ClearWays();
        if (!RunWays.Offered(model))
        {
            LoadWaysAgain();
            return;
        }
        ShowWays = true;
        var split = RunWays.IsSplit(model);
        var way = RunWays.Of(model);
        var recommended = RunWays.Recommended(model);
        var cut = model.Cut;
        var npuMs = _project.Headline.IsBuilt ? _project.Headline.InferenceTimeMs : null;
        var fast = cut?.Decoder == "yolo-v8" ? RunWayTimes.FastYolo(model, _project.Options.Convert.NumClass) : null;
        var ortFile = OrtFiles.ModelName(BuildPaths.For(_services.Projects, _project)?.Stem ?? System.IO.Path.GetFileNameWithoutExtension(FileName));
        var part = cut?.Decoder is not null ? "박스 계산" : "잘라낸 부분";
        LoadWaysAgain();
        CanChooseBasic = RunWays.CanBasic(model);

        if (split)
        {
            var accepted = way == RunWays.Ort;
            var facts = check?.Split;
            // checked split after it came in whole: the yes cuts the NPU part first (the yes of an earlier check is asked again)
            var cutFirst = RunWays.NeedsSplitCut(model);
            WaysCaption = accepted ? "ONNX Runtime으로 돌립니다"
                : cutFirst && model.RunWay == RunWays.Ort ? "NPU가 맡을 앞부분을 아직 떼어 내지 않았어요. 떼어 내야 빌드할 수 있어요."
                : "이 모델은 기본 방법으로 돌릴 수 없어요. ONNX Runtime으로 돌려 볼까요?";
            (BasicBadge, BasicBadgeKind) = ("이 모델은 안 돼요", ChipKind.Bad);
            BasicText = "NPU가 못 하는 연산이 모델 중간에 있어요. 그 뒤의 계산" + (facts?.CpuHasLearned != false ? "(학습된 층 포함)" : "") + "은 보드 프로그램으로 옮길 수 없어요.";
            (OrtBadge, OrtBadgeKind) = accepted ? ("", ChipKind.Muted) : ("제안", ChipKind.Info);
            OrtText = "앞부분은 NPU가, 나머지는 ONNX Runtime이 보드의 CPU로 계산해요. 출력은 원래 모델과 같아요.";
            OrtSlowText = "느려요 · 나머지는 보드의 CPU가 계산해요";
            (OrtIsOffer, ShowAcceptOrt) = (!accepted, !accepted);
            WaysNextNote = accepted ? $"나뉘는 곳은 앱이 정했어요 · 빌드할 때 ONNX Runtime용 모델({ortFile})을 만들어요"
                : cutFirst ? "누르면 앞부분을 먼저 떼어 내요 · 그 전에는 다음 단계로 갈 수 없습니다"
                : "정하기 전에는 다음 단계로 갈 수 없습니다";

            // an Ultralytics detection model: its outputs are boxes, which the app draws (the user's request of 2026-12-09)
            var boxes = ModelBoxes.Of(_services.Projects, _project);
            if (!accepted)
            {
                OrtFacts.Add(new WayFact("NPU가 계산", $"앞부분 · 연산 {facts?.NpuOps ?? cut?.KeptOps ?? 0:N0}개"));
                OrtFacts.Add(new WayFact("CPU가 계산", $"나머지 · 연산 {facts?.CpuOps ?? cut?.CpuOps ?? 0:N0}개"));
                OrtFacts.Add(new WayFact("출력", "원래 모델과 같아요", OutputText(model, graph)));
                if (boxes is not null)
                    OrtFacts.Add(new WayFact("상자", "앱이 그려요", $"객체 검출 모델 · 클래스 {boxes.Names.Count}개 (모델 파일의 이름)"));
                OrtFacts.Add(new WayFact("실행 시간", RunWayTimes.NoEstimateValue, RunWayTimes.NoEstimateWhy));
            }
            else
            {
                Changes.Add(new FactRow("2 설정", boxes is null ? "박스 계산 설정이 없어요. 모델 안의 계산을 그대로 씁니다."
                    : $"박스 계산 설정이 없어요. 상자는 모델 출력에서 읽고, 클래스 이름 {boxes.Names.Count}개는 모델 파일의 것을 써요."));
                Changes.Add(new FactRow("4 빌드", "NPU 부분을 만들고 ONNX Runtime용 모델까지 만들어요."));
                Changes.Add(new FactRow("5 결과", boxes is null ? "PC에서 같은 계산으로 출력값을 미리 봐요." : "PC에서 같은 계산으로 찾은 물체를 사진 위에 그려 봐요."));
                Changes.Add(new FactRow("6 성능", "NPU 부분의 메모리와 계산량을 보여 줘요. 실행 시간은 미리 추정할 수 없어요."));
                Changes.Add(new FactRow("7 내보내기", boxes is null ? "ONNX Runtime용 모델과 파이썬 예제가 나와요. 보드 폴더는 없어요."
                    : "ONNX Runtime용 모델과 찾은 물체를 찍는 파이썬 예제가 나와요. 보드 폴더는 없어요."));
                Changes.Add(new FactRow("보드 › 실행", boxes is null ? "ONNX Runtime으로 실행해요." : "ONNX Runtime으로 실행하고 찾은 물체를 상자로 그려요."));
            }
        }
        else
        {
            WaysCaption = "보드에서 이 모델을 어떻게 돌릴지 골라요";
            WaysNote = "언제든 바꿀 수 있어요 · NPU 부분은 다시 만들지 않습니다";
            (BasicBadge, BasicBadgeKind) = recommended == RunWays.Basic ? ("추천", ChipKind.Ok) : ("", ChipKind.Muted);
            BasicText = "보드 프로그램으로 만들어요. tcnnapp이나 내 C 프로그램으로 실행해요.";
            if (cut is not null)
                BasicLines.Add(new FactRow(part, cut.Decoder switch
                {
                    "yolo-v8" => "앱이 넣는 빠른 코드" + (fast is { } f ? " · " + RunWayTimes.Say(f) : ""),
                    "ssd" => "앱이 넣는 코드",
                    _ => cut.BoardCodeGaps is { Count: > 0 } ? "C로 옮기지 못하는 연산이 있어 출력값만 나와요" : "앱이 C 코드로 옮겨 넣어요",
                }));
            BasicLines.Add(new FactRow("보드에 설치할 것", "없음"));
            (OrtBadge, OrtBadgeKind) = recommended == RunWays.Ort ? ("추천", ChipKind.Ok) : ("", ChipKind.Muted);
            OrtText = "모델 파일 하나로 만들어요. 내 파이썬 프로그램에서 ONNX Runtime으로 실행해요.";
            if (cut is not null)
                OrtLines.Add(new FactRow(part, "보드의 CPU가 계산"));
            OrtLines.Add(new FactRow("보드에 설치할 것", "ONNX Runtime"));
            OrtLines.Add(new FactRow("실행 시간", RunWayTimes.NoEstimateValue));
            WaysNextNote = way == RunWays.Ort ? $"빌드할 때 ONNX Runtime용 모델({ortFile})도 만들어요" : NextNote;

            if (cut is not null && recommended == RunWays.Ort)
            {
                // the board code cannot do the part behind the cut: only ONNX Runtime gives the model's own outputs
                CompareTitle = "ONNX Runtime을 추천하는 까닭";
                CompareText = $"잘라낸 부분에 앱이 C 코드로 옮기지 못하는 연산({string.Join(", ", cut.BoardCodeGaps!.Take(3))}{(cut.BoardCodeGaps!.Count > 3 ? " 등" : "")})이 있어요. 기본으로는 자른 곳의 출력값만 나오고, ONNX Runtime은 원래 모델의 출력을 그대로 내요.";
            }
            else if (cut is not null && way == RunWays.Basic)
            {
                CompareTitle = "기본을 추천하는 까닭";
                CompareText = cut.Decoder is not null
                    ? "NPU가 못 하는 것이 끝의 박스 계산뿐이에요. 그 계산은 앱이 넣는 코드가 훨씬 빨라요."
                    : "잘라낸 부분은 빌드할 때 앱이 C 코드로 옮겨요. 보드의 CPU에서 ONNX Runtime보다 훨씬 빨라요.";
                if (fast is { } f)
                {
                    Compare.Add(new FactRow("기본", npuMs is { } npu ? "그림 한 장 " + RunWayTimes.Say(npu + f) : "박스 계산 " + RunWayTimes.Say(f)));
                    Compare.Add(new FactRow("ONNX Runtime", RunWayTimes.NoEstimateValue));
                    CompareNote = npuMs is null ? "NPU 시간은 빌드하면 더해서 보여 드려요." : "";
                }
            }
            else if (cut is not null && way == RunWays.Ort && recommended == RunWays.Basic)
            {
                SlowTitle = "기본보다 느려요";
                SlowText = $"{part}을 보드의 CPU에서 ONNX Runtime이 돌려요. {RunWayTimes.NoEstimate} 파이썬 프로그램에서 써야 할 때 고르세요.";
            }
        }
        HasOrtFacts = OrtFacts.Count > 0;
        HasChanges = Changes.Count > 0;
        HasCompare = CompareTitle.Length > 0;
        HasCompareRows = Compare.Count > 0;
        ShowBoardNote = way == RunWays.Ort;
        if (ShowBoardNote)
        {
            RefreshBoardNote();
            _ = _shell.Board.ReadOrtAsync();
        }
    }

    /// <summary>
    /// "output0 · [1, 300, 6]" for the first output of the model as it came in (what ONNX Runtime gives), and how many
    /// more there are. The graph of the check has them; the facts of a cut model are the cut copy's.
    /// </summary>
    private static string OutputText(ProjectModel model, ModelGraphReport? graph)
    {
        List<(string Name, string Shape)> outputs = graph?.Graph.Outputs is { Count: > 0 } drawn
            ? drawn.Select(o => (o.Name, o.Shape is { Count: > 0 } dims ? string.Join(", ", dims.Select(d => d?.ToString(CultureInfo.InvariantCulture) ?? "?")) : "")).ToList()
            : model.Original is null ? (model.Facts?.Outputs ?? []).Select(o => (o.Name, string.Join(", ", o.Shape))).ToList()
            : [];
        if (outputs.Count == 0)
            return "";
        var (name, shape) = outputs[0];
        var text = shape.Length > 0 ? $"{name} · [{shape}]" : name;
        return outputs.Count > 1 ? $"{text} 외 {outputs.Count - 1}개" : text;
    }

    /// <summary>The note of the first tile of a split model: "행렬 곱 4곳 · 끝 1곳".</summary>
    private static string BlockingNote(SplitFacts? facts)
    {
        var groups = facts?.Blocking ?? [];
        var parts = new List<string>();
        var middle = groups.Where(g => g.Middle).ToList();
        if (middle.Count > 0)
            parts.Add((middle.All(g => g.Op is "MatMul" or "Einsum") ? "행렬 곱 " : "중간 ") + $"{middle.Sum(g => g.Count)}곳");
        var end = groups.Where(g => !g.Middle).Sum(g => g.Count);
        if (end > 0)
            parts.Add($"끝 {end}곳");
        return parts.Count > 0 ? string.Join(" · ", parts) : "그 뒤에 학습된 층이 있어요";
    }

    /// <summary>"어텐션 블록의 행렬 곱 · 중간 4곳", "모델 끝의 검출 후처리".</summary>
    private static string BlockingReason(BlockingGroup group)
    {
        var brief = ErrorClassifier.BriefOf(group.Op, group.Middle);
        if (group.Middle)
            return $"{brief} · 중간 {group.Count}곳";
        return brief == ErrorClassifier.DetectionPostProcess
            ? $"모델 끝의 {brief}" + (group.Count > 1 ? $" · {group.Count}곳" : "")
            : $"{brief} · 끝부분 {group.Count}곳";
    }

    private void UpdateButtons()
    {
        // with the "실행 방법" card the way forward is there, and the graph button moves up into the title row
        ShowGraphPrimary = CanOpenGraph && GraphIsPrimary && !ShowWays;
        ShowGraphSecondary = CanOpenGraph && !GraphIsPrimary && !ShowWays;
        ShowNextPrimary = HasModel && !GraphIsPrimary && !SuggestOtherModel && !ShowWays;
        ShowNextSecondary = HasModel && GraphIsPrimary && !SuggestOtherModel && !ShowWays;
        ShowRecheck = CanRecheck && CheckMessageTitle.Length > 0;
        ShowTitleGraph = CanOpenGraph && ShowWays;
    }

    private static CutEffect Effect(ModelGraphReport report, IReadOnlyList<string> nodes)
    {
        var graph = new CutGraph(report);
        return graph.Evaluate(graph.IdsOf(nodes));
    }

    /// <summary>
    /// Where the operators that cannot run sit inside the tail of the strip, 0 = at the cut, 1 = at the output.
    /// <paramref name="tailIsGone"/>: the tail is what a cut removes; otherwise it is everything that cannot reach the NPU.
    /// </summary>
    private static IReadOnlyList<double> Ticks(ModelGraphReport report, CutEffect effect, bool tailIsGone)
    {
        var tail = report.Graph.Nodes
            .Where(n => tailIsGone ? effect.StateOf(n.Id) is CutState.Gone : n.State != "ok")
            .OrderBy(n => n.Id).ToList();
        if (tail.Count == 0)
            tail = report.Graph.Nodes.Where(n => n.State != "ok").OrderBy(n => n.Id).ToList();
        var ticks = new List<double>();
        for (var i = 0; i < tail.Count; i++)
            if (tail[i].State == "bad")
                ticks.Add((i + 0.5) / tail.Count);
        return ticks;
    }

    private static string FormatName(string format) => format switch
    {
        "onnx" => "ONNX", "tflite" => "TensorFlow Lite", "darknet" => "Darknet (.cfg)", "enlight" => "ENLIGHT (.enlight)", var f => f,
    };

    /// <summary>Import stages arrive on a background thread.</summary>
    private static void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(action);
    }
}
