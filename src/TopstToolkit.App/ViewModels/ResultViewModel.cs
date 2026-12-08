using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TopstToolkit.App.Controls;
using TopstToolkit.App.Services;
using TopstToolkit.Core.Pipeline;
using TopstToolkit.Core.Presets;
using TopstToolkit.Core.Projects;
using TopstToolkit.Core.Results;
using TopstToolkit.Engine.Parsing;

namespace TopstToolkit.App.ViewModels;

/// <summary>One check picture with what the board network (INT8) and the original network (FP32) found in it.</summary>
public partial class ResultImage : ObservableObject
{
    public required string Name { get; init; }
    public required string Path { get; init; }
    public ImageSource? Thumb { get; init; }
    public SimImageResult? Int8 { get; init; }
    public SimImageResult? Fp32 { get; init; }
    [ObservableProperty] private bool _isSelected;
}

/// <summary>A class that can be shown or hidden on the picture.</summary>
public partial class ClassToggle(int classNumber, string name, Brush swatch) : ObservableObject
{
    public int ClassNumber { get; } = classNumber;
    public string Name { get; } = name;
    public Brush Swatch { get; } = swatch;
    [ObservableProperty] private bool _isOn = true;
}

/// <summary>One line of the comparison table.</summary>
/// <param name="DeltaKind">down, up, same, new or lost — decides the colour of <paramref name="DeltaText"/>.</param>
public sealed record ResultRow(Brush Swatch, string Name, string ScoreText, string DeltaText, string DeltaKind);

/// <summary>
/// Step 5 "결과": the check pictures with the boxes drawn by the app, the board network next to the original one,
/// and what quantization changed (design §5.5). Layout-independent.
/// </summary>
public partial class ResultViewModel : ObservableObject, IPageViewModel
{
    private static readonly Color[] Palette =
    [
        Color.FromRgb(0x3D, 0x8A, 0xED), Color.FromRgb(0xD9, 0x77, 0x06), Color.FromRgb(0x1E, 0x9E, 0x75), Color.FromRgb(0x9B, 0x5D, 0xE5),
        Color.FromRgb(0xE0, 0x45, 0x7B), Color.FromRgb(0x0E, 0xA5, 0xB7), Color.FromRgb(0x7C, 0x8A, 0x16), Color.FromRgb(0xC2, 0x41, 0x0C),
    ];

    private readonly AppServices _services;
    private readonly ShellViewModel _shell;
    private readonly ProjectFile _project;
    private IReadOnlyList<string>? _displayNames;
    private IReadOnlyList<DetectionMatch> _matches = [];
    private readonly Dictionary<int, Color> _classColors = new();

    /// <summary>
    /// The project runs with ONNX Runtime and its model gives boxes by itself (<see cref="ModelBoxes"/>): the boxes are read
    /// from what the PC computed behind the NPU, the way the board's program reads them (the user's request of 2026-12-09).
    /// </summary>
    private ModelBoxes? _modelBoxes;

    public ResultViewModel(AppServices services, ShellViewModel shell, ProjectFile project)
    {
        _services = services;
        _shell = shell;
        _project = project;
    }

    public ObservableCollection<ResultImage> Images { get; } = [];
    public ObservableCollection<ClassToggle> Classes { get; } = [];
    public ObservableCollection<ResultRow> Rows { get; } = [];
    public ObservableCollection<FactRow> Facts { get; } = [];

    /// <summary>Completes when the page has finished reading results; screen captures wait for it.</summary>
    public Task Ready { get; private set; } = Task.CompletedTask;

    [ObservableProperty] private bool _hasResults;
    [ObservableProperty] private string _emptyTitle = "";
    [ObservableProperty] private string _emptyText = "";
    [ObservableProperty] private bool _isStale;
    [ObservableProperty] private ResultImage? _selected;
    [ObservableProperty] private BitmapSource? _picture;
    [ObservableProperty] private string _caption = "";

    // what kind of answer the selected picture has
    [ObservableProperty] private bool _isDetection;
    [ObservableProperty] private bool _isClassification;
    [ObservableProperty] private bool _isTensor;
    [ObservableProperty] private bool _hasFp32;
    // the boxes on screen are the toolkit's (it drew a picture of them too); not those the app read from a model run with
    // ONNX Runtime, whose toolkit result is the NPU part's alone
    [ObservableProperty] private bool _hasToolkitPicture = true;

    // which network is on screen
    [ObservableProperty] private bool _isInt8 = true;
    [ObservableProperty] private bool _isFp32;
    [ObservableProperty] private bool _isBoth;
    [ObservableProperty] private IReadOnlyList<BoxOverlay> _primaryBoxes = [];
    [ObservableProperty] private IReadOnlyList<BoxOverlay> _secondaryBoxes = [];
    [ObservableProperty] private string _primaryCaption = "";
    [ObservableProperty] private string _secondaryCaption = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ZoomText))]
    private double _zoom = 1.0;

    public string ZoomText => $"{Zoom * 100:0}%";

    [ObservableProperty] private string _calloutText = "";
    [ObservableProperty] private bool _isCalloutWarning;

    // the heads of the table of found objects: the board network's score and the change against the original, or for
    // the boxes of a model run with ONNX Runtime its score alone
    [ObservableProperty] private string _scoreHead = "INT8";
    [ObservableProperty] private string _deltaHead = "원본 대비";

    // the headline number
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTimeCard))]
    private bool _hasTime;

    /// <summary>
    /// The project runs with ONNX Runtime: the card says the time cannot be estimated instead of a number (the user's
    /// decision of 2026-12-08, <see cref="RunWayTimes.NoEstimate"/>).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTimeCard))]
    private bool _noTime;

    public bool ShowTimeCard => HasTime || NoTime;

    [ObservableProperty] private string _timeText = "";
    [ObservableProperty] private string _fpsText = "";

    /// <summary>Under the number: how the estimate was made, as 6 성능 says it.</summary>
    [ObservableProperty] private string _timeNote = "";

    [ObservableProperty] private string _timeTitle = "보드에서의 추정 추론 시간";

    public void OnShown() => Ready = ReloadAsync();

    private async Task ReloadAsync()
    {
        var keep = Selected?.Name;
        IsStale = _project.Headline is { IsBuilt: true, NeedsRebuild: true };
        var paths = BuildPaths.For(_services.Projects, _project);
        NoTime = _project.Headline.IsBuilt && RunWayTimes.NotEstimated(_project);
        HasTime = !NoTime && _project.Headline.InferenceTimeMs is not null;
        if (HasTime && _project.Headline.InferenceTimeMs is { } ms)
        {
            TimeText = ms.ToString("0.0", CultureInfo.InvariantCulture);
            FpsText = $"약 {1000 / ms:0} FPS";
            TimeNote = paths is not null && PerfResult.ParseFile(paths.PerfJson) is { } perf
                ? PerfViewModel.BasisOf(_project, perf, TopstToolkit.Engine.Helpers.BoardTimeEstimate.ParseFile(paths.BoardTimeJson)) switch
                {
                    EstimateBasis.BoardCorrected => "보드에서 잰 값으로 맞춘 추정",
                    EstimateBasis.BoardClocks => "보드의 클럭으로 계산한 추정",
                    _ => "예제 클럭 기준 — 보드 기준 아님",
                }
                : "";
        }
        TimeTitle = NoTime ? "보드에서의 실행 시간" : "보드에서의 추정 추론 시간";

        List<ResultImage> images = [];
        _modelBoxes = null;
        if (paths is not null && _project.Headline.IsBuilt)
        {
            var testFiles = _services.Data.TestImages(_project);
            images = await Task.Run(() =>
            {
                _displayNames = LabelImporter.DisplayNames(_services.Projects, _project);
                _modelBoxes = RunWays.Of(_project.Model) == RunWays.Ort ? ModelBoxes.Of(_services.Projects, _project) : null;
                var int8 = ProjectBuilder.LoadResults(paths.Int8ResultDir).ToDictionary(r => System.IO.Path.GetFileName(r.ResultDir), StringComparer.OrdinalIgnoreCase);
                var fp32 = ProjectBuilder.LoadResults(paths.Fp32ResultDir).ToDictionary(r => System.IO.Path.GetFileName(r.ResultDir), StringComparer.OrdinalIgnoreCase);
                return testFiles.Select(file =>
                {
                    var stem = System.IO.Path.GetFileNameWithoutExtension(file);
                    return new ResultImage
                    {
                        Name = System.IO.Path.GetFileName(file), Path = file, Thumb = ImageLoader.Thumbnail(file, 184),
                        Int8 = int8.GetValueOrDefault(stem), Fp32 = fp32.GetValueOrDefault(stem),
                    };
                }).Where(i => i.Int8 is not null).ToList();
            });
        }

        Images.Clear();
        foreach (var image in images)
            Images.Add(image);
        HasResults = Images.Count > 0;
        if (!HasResults)
        {
            (EmptyTitle, EmptyText) = _project.Headline.IsBuilt
                ? ("보여 줄 결과가 없어요", "결과 확인용 사진이 바뀌었을 수 있어요. 4 빌드를 다시 실행해 주세요.")
                : ("아직 빌드하지 않았어요", "4 빌드를 끝내면 사진 위에 결과를 보여 드립니다.");
            Selected = null;
            return;
        }
        Selected = Images.FirstOrDefault(i => i.Name == keep) ?? Images[0];
        await ShowSelectedAsync();
    }

    partial void OnSelectedChanged(ResultImage? oldValue, ResultImage? newValue)
    {
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null) newValue.IsSelected = true;
    }

    [RelayCommand]
    private async Task SelectAsync(ResultImage? image)
    {
        if (image is null || ReferenceEquals(image, Selected))
            return;
        Selected = image;
        await ShowSelectedAsync();
    }

    private async Task ShowSelectedAsync()
    {
        if (Selected is not { } image)
            return;
        var path = image.Path;
        Picture = path.EndsWith(".npy", StringComparison.OrdinalIgnoreCase) ? null : await Task.Run(() => ImageLoader.Full(path));
        Zoom = 1.0;

        var int8 = image.Int8?.Parsed;
        var fp32 = image.Fp32?.Parsed;
        // a model of kind 기타 that gives boxes by itself, run with ONNX Runtime: its boxes in what the PC computed behind
        // the NPU. Only one side: the original model (FP32) was not run behind the NPU.
        var found = _modelBoxes is { } boxes && Picture is { } shown && image.Int8 is { } ran
            ? await Task.Run(() => OrtDetections(boxes, ran, shown.PixelWidth, shown.PixelHeight))
            : null;
        HasFp32 = found is null && fp32 is not null && fp32.Kind == int8?.Kind;
        HasToolkitPicture = found is null;
        if (!HasFp32 && (IsFp32 || IsBoth))
            IsInt8 = true;
        IsDetection = found is not null || int8?.Kind == SimResultKind.Detection;
        IsClassification = found is null && int8?.Kind == SimResultKind.Classification;
        IsTensor = found is null && int8?.Kind is SimResultKind.Tensor or SimResultKind.Unrecognized or null;
        (ScoreHead, DeltaHead) = found is null ? ("INT8", "원본 대비") : ("점수", "");

        Classes.Clear();
        Rows.Clear();
        Facts.Clear();
        _classColors.Clear();
        _matches = [];
        var size = Picture is { } p ? $" · {p.PixelWidth}×{p.PixelHeight}" : "";

        if (IsDetection)
        {
            var detections = found ?? int8!.Detections;
            _matches = ResultComparer.Match(detections, HasFp32 ? fp32!.Detections : []);
            foreach (var d in _matches.Select(m => m.Any))
            {
                if (_classColors.ContainsKey(d.ClassNumber))
                    continue;
                var color = Palette[_classColors.Count % Palette.Length];
                _classColors[d.ClassNumber] = color;
                var toggle = new ClassToggle(d.ClassNumber, NameOf(d), Frozen(color));
                toggle.PropertyChanged += (_, _) => UpdateBoxes();
                Classes.Add(toggle);
            }
            // highest board score first; objects the board network lost come last
            foreach (var m in _matches.OrderByDescending(m => m.Int8?.ScorePercent ?? -1))
                Rows.Add(ToRow(m));
            Caption = $"{image.Name}{size} · {detections.Count}개 검출";
            if (found is null)
                UpdateDetectionCallout();
            else
            {
                IsCalloutWarning = false;
                var limit = $"점수 {_project.Options.Compile.ThConf * 100:0}% 이상";
                CalloutText = found.Count == 0
                    ? $"이 사진에서는 {limit}인 물체를 찾지 못했어요. 보드에서 ONNX Runtime이 낼 결과를 PC에서 같은 계산으로 미리 본 거예요."
                    : $"보드에서 ONNX Runtime이 낼 결과를 PC에서 같은 계산으로 미리 본 거예요. {limit}인 물체만 그려요.";
            }
        }
        else if (IsClassification)
        {
            var name = ClassName(int8!);
            Facts.Add(new FactRow("보드용 (INT8)", name));
            if (HasFp32)
                Facts.Add(new FactRow("원본 (FP32)", ClassName(fp32!)));
            Caption = $"{image.Name}{size} · {name}";
            var same = !HasFp32 || fp32!.ClassNumber == int8!.ClassNumber;
            IsCalloutWarning = !same;
            CalloutText = !HasFp32 ? "원본 모델의 결과가 없어 비교하지 못했어요."
                : same ? "보드용으로 바꾼 뒤에도 원본과 같은 답을 냅니다."
                : "보드용으로 바꾸면서 답이 달라졌어요. 캘리브레이션 사진을 실제 사용 환경의 사진으로 바꾸면 나아질 수 있습니다.";
        }
        else
        {
            // a model the app cut whose part behind the cut became board code (design §5.8, stage 나), or the rest of a split
            // model that ONNX Runtime computes on the board (design §11): the PC computed the same part from these NPU
            // outputs, so the model's own outputs are shown next to the NPU's
            var split = _project.Model is { } model && RunWays.IsSplit(model);
            var tail = image.Int8 is { } run && (split || ProjectBuilder.BoardPostProcessOf(_project) == TopstToolkit.Engine.Board.TailCode.Kind)
                ? TailFiles.RunFor(_services.Projects.FoldersOf(_project).TailDir, System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(run.ResultDir)))
                : null;
            Facts.Add(new FactRow(tail is null ? "출력 모양" : "NPU 출력 모양", ShapeText(int8?.TensorShape) ?? "알 수 없음", Mono: true));
            foreach (var output in tail?.Outputs ?? [])
            {
                Facts.Add(new FactRow("모델 출력 " + output.Name, output.ShapeText, Mono: true));
                Facts.Add(new FactRow("  값 범위", $"{Number(output.Min)} ~ {Number(output.Max)}", Mono: true));
            }
            Caption = image.Name;
            IsCalloutWarning = false;
            CalloutText = tail is not null
                ? RunWays.Of(_project.Model) == RunWays.Ort
                    ? "뒤쪽 계산은 보드에서 ONNX Runtime이 보드의 CPU로 합니다. 모델 출력은 같은 계산을 PC에서 해 본 값이에요."
                    : "잘라낸 뒤쪽 구간은 보드에서 net.so의 C 코드가 계산합니다. 모델 출력은 같은 계산을 PC에서 해 본 값이에요."
                : split
                    ? "뒤쪽 계산은 보드에서 ONNX Runtime이 합니다. PC에서 미리 계산하지 못해 NPU 부분의 출력만 보여 드려요."
                    : "이 모델은 출력값을 그대로 냅니다. 숫자는 결과 폴더의 파일에 들어 있어요.";
        }
        UpdateBoxes();
    }

    /// <summary>
    /// The boxes the board's program reads for one check picture, from what the PC computed behind the NPU, in the
    /// picture's pixels, best first; classes from 0 with the model file's names. Null when nothing there reads as boxes.
    /// </summary>
    private IReadOnlyList<Detection>? OrtDetections(ModelBoxes boxes, SimImageResult run, int pictureWidth, int pictureHeight)
    {
        if (ModelBoxes.InputSizeOf(_project.Model?.Facts) is not var (width, height))
            return null;
        var tailDir = _services.Projects.FoldersOf(_project).TailDir;
        var picture = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(run.ResultDir));
        var compile = _project.Options.Compile;
        if (boxes.FindInTail(tailDir, picture, width, height, compile.ThConf, compile.ThIou) is not { } found)
            return null;
        var letterbox = _project.Options.Convert.Letterbox;
        return found.Select((box, index) =>
        {
            var b = ModelBoxes.ToPicture(box, width, height, pictureWidth, pictureHeight, letterbox);
            var label = b.Class >= 0 && b.Class < boxes.Names.Count ? boxes.Names[b.Class] : b.Class.ToString(CultureInfo.InvariantCulture);
            return new Detection(index, b.X1, b.Y1, b.X2, b.Y2, b.Score * 100, b.Class, label);
        }).ToList();
    }

    private static string Number(double? value) => value is { } v ? v.ToString("G3", CultureInfo.InvariantCulture) : "?";

    /// <summary>"[1, 128, 80, 80]" for the simulator's "torch.Size([1, 128, 80, 80])".</summary>
    private static string? ShapeText(string? shape) =>
        shape is { } s && s.StartsWith("torch.Size(", StringComparison.Ordinal) && s.EndsWith(')') ? s["torch.Size(".Length..^1] : shape;

    // ---- which network is shown
    partial void OnIsInt8Changed(bool value) { if (value) UpdateBoxes(); }
    partial void OnIsFp32Changed(bool value) { if (value) UpdateBoxes(); }
    partial void OnIsBothChanged(bool value) { if (value) UpdateBoxes(); }

    private void UpdateBoxes()
    {
        var on = Classes.Where(c => c.IsOn).Select(c => c.ClassNumber).ToHashSet();
        IReadOnlyList<BoxOverlay> Boxes(Func<DetectionMatch, Detection?> side) => _matches
            .Select(side).OfType<Detection>().Where(d => on.Contains(d.ClassNumber))
            .Select(d => new BoxOverlay(d.X1, d.Y1, d.X2, d.Y2, $"{NameOf(d)} {d.ScorePercent:0}%", _classColors[d.ClassNumber]))
            .ToList();

        var int8 = Boxes(m => m.Int8);
        var fp32 = Boxes(m => m.Fp32);
        PrimaryBoxes = IsFp32 ? fp32 : int8;
        SecondaryBoxes = fp32;

        // classification: the answer is written on the picture; which network it is stands above the picture
        var int8Class = IsClassification && Selected?.Int8?.Parsed is { } a ? ClassName(a) : "";
        var fp32Class = IsClassification && Selected?.Fp32?.Parsed is { } b ? ClassName(b) : "";
        PrimaryCaption = IsFp32 ? fp32Class : int8Class;
        SecondaryCaption = fp32Class;
    }

    private ResultRow ToRow(DetectionMatch m)
    {
        var d = m.Any;
        var swatch = Frozen(_classColors[d.ClassNumber]);
        var score = m.Int8 is { } i ? i.ScorePercent.ToString("0.0", CultureInfo.InvariantCulture) + "%" : "—";
        var (text, kind) = m switch
        {
            { Int8: null } => ($"원본에만 {m.Fp32!.ScorePercent:0.0}%", "lost"),
            { Fp32: null } => (HasFp32 ? "새로 검출" : "", "new"),
            { ScoreDelta: <= -0.05 } => ($"▼ {-m.ScoreDelta:0.0}", "down"),
            { ScoreDelta: >= 0.05 } => ($"▲ {m.ScoreDelta:0.0}", "up"),
            _ => ("같음", "same"),
        };
        return new ResultRow(swatch, NameOf(d), score, text, kind);
    }

    private void UpdateDetectionCallout()
    {
        if (!HasFp32)
        {
            IsCalloutWarning = false;
            CalloutText = "원본 모델의 결과가 없어 비교하지 못했어요. 아래는 보드용(INT8) 결과입니다.";
            return;
        }
        var lost = _matches.Count(m => m.Int8 is null);
        var paired = _matches.Where(m => m.ScoreDelta is not null).Select(m => m.ScoreDelta!.Value).ToList();
        var averageDrop = paired.Count == 0 ? 0 : -paired.Average();
        if (lost > 0)
        {
            IsCalloutWarning = true;
            CalloutText = $"원본에는 있고 보드용(INT8)에는 없는 검출이 {lost}개 있어요. \"나란히\"로 두 결과를 견주어 보세요. 보드용이 놓친 것이라면 캘리브레이션 사진을 실제 환경의 사진으로 바꾸거나 검출 최소 점수를 낮추면 나아질 수 있습니다.";
        }
        else if (averageDrop >= 5)
        {
            IsCalloutWarning = true;
            CalloutText = "INT8로 바꾸면서 점수가 내려갔어요. 캘리브레이션 사진을 실제 사용 환경의 사진으로 바꾸면 나아질 수 있습니다.";
        }
        else
        {
            IsCalloutWarning = false;
            CalloutText = _matches.Count == 0 ? "이 사진에서는 아무것도 찾지 못했어요. 원본 모델도 같습니다."
                : "보드용으로 바꾼 뒤에도 원본과 거의 같은 결과입니다.";
        }
    }

    /// <summary>The project's own display name, a built-in Korean name, or the toolkit label.</summary>
    private string NameOf(Detection d) =>
        _displayNames is { } names && d.ClassNumber >= 0 && d.ClassNumber < names.Count ? names[d.ClassNumber] : LabelNames.Display(d.Label);

    private string ClassName(SimResult r) =>
        _displayNames is { } names && r.ClassNumber is { } n && n >= 0 && n < names.Count ? names[n] : LabelNames.Display(r.ClassLabel ?? r.ClassNumber?.ToString(CultureInfo.InvariantCulture) ?? "");

    [RelayCommand]
    private void ZoomIn() => Zoom = Math.Min(8, Zoom * 1.25);

    [RelayCommand]
    private void ZoomOut() => Zoom = Math.Max(1, Zoom / 1.25);

    [RelayCommand]
    private void ZoomReset() => Zoom = 1;

    /// <summary>The picture the toolkit itself drew, for comparison with the app's drawing.</summary>
    [RelayCommand]
    private void OpenToolkitPicture()
    {
        if (Selected?.Int8?.ImageFile is { } file)
            _services.Dialogs.OpenWithShell(file);
        else if (Selected?.Int8?.ResultDir is { } dir)
            _services.Dialogs.ShowInExplorer(dir);
    }

    [RelayCommand]
    private void OpenResultFolder()
    {
        if (Selected?.Int8?.ResultDir is { } dir)
            _services.Dialogs.ShowInExplorer(dir);
    }

    [RelayCommand]
    private void GoToData() => _shell.NavigateTo("data");

    [RelayCommand]
    private void GoToBuild() => _shell.NavigateTo("build");

    [RelayCommand]
    private void GoToPerf() => _shell.NavigateTo("perf");

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
