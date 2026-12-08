using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TopstToolkit.App.Controls;
using TopstToolkit.App.Services;
using TopstToolkit.App.ViewModels;
using TopstToolkit.Core.Board;
using TopstToolkit.Core.Export;
using TopstToolkit.Core.Pipeline;
using TopstToolkit.Core.Presets;
using TopstToolkit.Core.Projects;

namespace TopstToolkit.App.Dev;

/// <summary>
/// Development aid: renders the window content (title bar + layout) at 1280 × 800 and saves PNG files, with no window
/// shown. Two modes:
/// <list type="bullet">
/// <item><c>--demo</c>: a throw-away workspace with the three projects of the mockups; every screen once.</item>
/// <item><c>--run &lt;model&gt;</c>: the real thing — brings the model in and builds it through the same view models
/// the window uses, and captures each step with real data. Also writes <c>run.txt</c> with what happened.</item>
/// <item><c>--project &lt;id&gt;</c>: opens a project an earlier <c>--run</c> left in the capture workspace and captures
/// its screens again, without building (quick, for working on the look of a screen).</item>
/// <item><c>--check &lt;model&gt;</c>: brings the model in — which checks it (design §5.7) — and captures step 1 and
/// the graph "자를 곳" in the states a user can reach, without building (about ten seconds).</item>
/// <item><c>--late-split &lt;model&gt;</c>: a split model in a project from before the split was found, through
/// [ONNX Runtime으로 진행], the build and [다시 점검] (<see cref="LateSplitAsync"/>).</item>
/// </list>
/// </summary>
internal static class ScreenCapture
{
    /// <summary>
    /// <c>TOPST_SHOTS_SIZE=1120x680</c>: the pictures at another window size, to see a screen in a small window (1120 × 680
    /// is the smallest the window gets). 1280 × 800, the window at its first start, when unset.
    /// </summary>
    private static readonly (int Width, int Height) WindowSize =
        Environment.GetEnvironmentVariable("TOPST_SHOTS_SIZE")?.Split('x') is [var w, var h]
        && int.TryParse(w, out var width) && int.TryParse(h, out var height) && width is >= 1120 and <= 3840 && height is >= 680 and <= 2160
            ? (width, height) : (1280, 800);
    private static int Width => WindowSize.Width;
    private static int Height => WindowSize.Height;

    /// <summary>
    /// <c>TOPST_SHOTS_SCALE=2</c>: the stills at twice the pixels (2560 × 1600, text drawn sharp, for a web page); frames
    /// for animations stay at 1280 × 800. 1 when unset.
    /// </summary>
    private static readonly double StillScale =
        double.TryParse(Environment.GetEnvironmentVariable("TOPST_SHOTS_SCALE"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var scale) && scale is >= 1 and <= 3 ? scale : 1;

    /// <summary>
    /// <c>TOPST_SHOTS_FRAMES=&lt;seconds&gt;</c>: while a model is brought in and built (<c>--run</c>), a 1280 × 800 picture
    /// that often into <c>&lt;prefix&gt;-frames\</c>, to make an animation of the app at work from.
    /// </summary>
    private static readonly double FrameSeconds =
        double.TryParse(Environment.GetEnvironmentVariable("TOPST_SHOTS_FRAMES"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds > 0 ? seconds : 0;

    /// <summary><c>TOPST_SHOTS_NOLOG=1</c>: the log panel stays closed in the frames (its lines show the capture's folders).</summary>
    private static readonly bool FramesWithoutLog = Environment.GetEnvironmentVariable("TOPST_SHOTS_NOLOG") == "1";

    /// <summary>Saves numbered 1280 × 800 frames while it runs (<see cref="FrameSeconds"/>); does nothing when that is 0.</summary>
    private sealed class FrameRecorder : IDisposable
    {
        private readonly DispatcherTimer? _timer;
        private int _count;

        public FrameRecorder(FrameworkElement host, string folder, ShellViewModel? shell = null)
        {
            if (FrameSeconds <= 0)
                return;
            Directory.CreateDirectory(folder);
            _count = Directory.GetFiles(folder, "*.png").Length;
            void Frame()
            {
                if (FramesWithoutLog && shell is not null)
                    shell.IsLogOpen = false;
                Save(host, Path.Combine(folder, $"{_count++:D4}.png"), scale: 1);
            }
            _timer = new DispatcherTimer(TimeSpan.FromSeconds(FrameSeconds), DispatcherPriority.Background, (_, _) => Frame(), host.Dispatcher);
            Frame();
            _timer.Start();
        }

        public void Dispose() => _timer?.Stop();
    }

    /// <summary>No dialogs while capturing: questions are answered yes, pickers pick nothing, nothing is opened.</summary>
    private sealed class SilentDialogs : DialogService
    {
        /// <summary>What "pick a folder" answers; null = the user closed the picker.</summary>
        public string? Folder { get; set; }

        public override string? PickFile(string title, string filter) => null;
        public override IReadOnlyList<string> PickImages() => [];
        public override string? PickFolder(string title, string? initial = null) => Folder;

        /// <summary>What a question is answered with; a capture that draws the dialog answers no once.</summary>
        public bool Answer { get; set; } = true;

        /// <summary>The questions asked, for a capture that draws the dialog (<see cref="SaveConfirm"/>).</summary>
        public List<ConfirmRequest> Asked { get; } = [];

        public override bool Confirm(ConfirmRequest request)
        {
            Asked.Add(request);
            return Answer;
        }

        public override void ShowInExplorer(string path) { }
        public override void OpenWithShell(string path) { }
        public override void OpenUrl(string url) { }
    }

    public static async Task<int> RunAsync(string outDir, bool demo, string? model, string? forceOutput, string? prefix, string? projectId = null,
        string? checkModel = null, bool components = false, string? zooModel = null, string? board = null, string? boardVideo = null,
        string? intro = null, string? update = null, string? boardUtilities = null, bool install = false, bool remove = false,
        string? boardLibraries = null, string? librarySearch = null, string? libraryPut = null, string? libraryBuild = null, bool libraryRebuild = false,
        bool installOrt = false, bool removeOrt = false, string? expectRoot = null, double? cancelOrtAfter = null,
        double? cancelPythonAfter = null, bool boardOrt = false, string? boardStop = null, bool boardExport = false, string? boardSend = null,
        string? lateSplit = null)
    {
        outDir = Path.GetFullPath(outDir);
        Directory.CreateDirectory(outDir);
        try
        {
            // --update e2e hands over to a real Setup that starts the app again with the settings it finds: those must be a test's
            if (update == "e2e" && Environment.GetEnvironmentVariable(TopstToolkit.Core.Settings.AppSettings.PathVariable) is not { Length: > 0 })
                throw new InvalidOperationException("--update e2e installs for real: set TOPST_SETTINGS to a test settings file with its own WorkspaceRoot first.");
            if (update == "e2e")
                return await UpdateEndToEndAsync(outDir, prefix ?? "update");
            var workspace = Path.Combine(outDir, "_workspace");
            // the start-up animation plays over whatever an earlier capture left in the workspace (the guide: a real project)
            // a board utility downloaded by an earlier capture is used again (the second install of a test sends it from here)
            if (model is null && projectId is null && checkModel is null && intro is null && (boardUtilities is null or "demo") && (boardLibraries is null or "demo") && Directory.Exists(workspace))
                Directory.Delete(workspace, recursive: true);
            if (components && Environment.GetEnvironmentVariable(TopstToolkit.Core.Components.ComponentsRoot.EnvironmentVariable) is not { Length: > 0 })
                throw new InvalidOperationException("--components installs for real: set TOPST_COMPONENTS_ROOT to a test folder first, never the user's own components folder.");

            // its own settings file: a capture never writes into the user's settings (the model zoo saves a consent)
            var services = AppServices.Create(workspace, Path.Combine(outDir, "_settings.json"));
            // --build-source: the folder "pick a folder" answers with (④ 소스 폴더 고르기)
            services.Dialogs = new SilentDialogs { Folder = libraryBuild is null ? null : Path.GetFullPath(libraryBuild) };
            if (demo)
                SeedDemoProjects(services.Projects);

            var shell = new ShellViewModel(services);
            await shell.Home.CheckEngineAsync();
            var host = new ShellHost { DataContext = shell, Width = Width, Height = Height };

            if (model is not null)
                return await RunModelAsync(shell, services, host, outDir, Path.GetFullPath(model), forceOutput, prefix ?? "run");
            if (projectId is not null && board is not null && boardSend is not null)
                return await BoardSendAsync(shell, services, host, outDir, projectId, board, boardSend, prefix ?? "board-send");
            if (projectId is not null && board is not null && boardExport)
                return await BoardExportAsync(shell, services, host, outDir, projectId, board, prefix ?? "board-export");
            if (projectId is not null && board is not null && boardOrt)
                return await BoardOrtAsync(shell, services, host, outDir, projectId, board, boardVideo is null ? null : Path.GetFullPath(boardVideo), prefix ?? "board-ort", boardStop);
            if (projectId is not null && board is not null)
                return await BoardAsync(shell, services, host, outDir, projectId, board, boardVideo is null ? null : Path.GetFullPath(boardVideo), prefix ?? "board");
            if (projectId is not null)
                return await ReopenAsync(shell, services, host, outDir, projectId, prefix ?? projectId);
            if (checkModel is not null)
                return await CheckModelAsync(shell, host, outDir, Path.GetFullPath(checkModel), prefix ?? "check");
            if (lateSplit is not null)
                return await LateSplitAsync(shell, services, host, outDir, Path.GetFullPath(lateSplit), prefix ?? "late-split");
            if (components)
                return await ComponentsAsync(shell, services, host, outDir, prefix ?? "components");
            if (zooModel is not null)
                return await ZooAsync(shell, services, host, outDir, zooModel, prefix ?? "zoo");
            if (update is not null)
                return await UpdateDemoAsync(shell, services, host, outDir, prefix ?? "update");
            if (boardUtilities == "demo")
                return await BoardUtilitiesDemoAsync(shell, host, outDir, prefix ?? "utilities");
            if (boardUtilities is not null)
                return await BoardUtilitiesAsync(shell, host, outDir, boardUtilities, install, remove, prefix ?? "utilities", installOrt, removeOrt, expectRoot, cancelOrtAfter, cancelPythonAfter);
            if (boardLibraries == "demo")
                return await BoardLibrariesDemoAsync(shell, host, outDir, prefix ?? "libraries");
            if (boardLibraries is not null)
                return await BoardLibrariesAsync(shell, host, outDir, boardLibraries, librarySearch, libraryPut, libraryBuild, libraryRebuild, remove, prefix ?? "libraries");

            // --demo --intro 0.25,1.2,...: the start-up animation stopped at those seconds, over the demo home screen
            if (intro is not null)
            {
                shell.Home.Refresh();
                host.Measure(new Size(Width, Height));
                host.Arrange(new Rect(0, 0, Width, Height));
                host.UpdateLayout();
                foreach (var part in intro.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var seconds = double.Parse(part, System.Globalization.CultureInfo.InvariantCulture);
                    host.ShowIntroFrame(seconds);
                    Save(host, Path.Combine(outDir, $"{prefix ?? "intro"}-{seconds.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}.png"));
                }
                return 0;
            }

            shell.Home.Refresh();
            Save(host, Path.Combine(outDir, "01-home.png"));
            var silent = (SilentDialogs)services.Dialogs;
            // the question before a project goes, as the window shows it (Dialogs\ConfirmWindow), answered no
            if (shell.Home.Recent.FirstOrDefault() is { } asked)
            {
                silent.Answer = false;
                shell.Home.DeleteCommand.Execute(asked);
                silent.Answer = true;
                if (silent.Asked.LastOrDefault() is { } question)
                    SaveConfirm(host, question, Path.Combine(outDir, "01-home-delete.png"));
            }
            if (shell.Home.Recent.FirstOrDefault() is { } first)
            {
                shell.OpenProject(first.File);
                var n = 2;
                foreach (var step in shell.Steps)
                {
                    shell.NavigateCommand.Execute(step);
                    await Settle(shell);
                    Save(host, Path.Combine(outDir, $"{n++:00}-{step.Key}.png"));
                }
                shell.NavigateCommand.Execute(shell.SettingsItem);
                await Settle(shell);
                Save(host, Path.Combine(outDir, $"{n++:00}-settings.png"));
                // the question before the model of a built project is changed: a dialog without a red button
                shell.NavigateTo("model");
                await Settle(shell);
                if (shell.CurrentPage is ModelStepViewModel modelStep && first.File.Headline.IsBuilt)
                {
                    silent.Answer = false;
                    await modelStep.ImportAsync(@"D:\모델\yolov8n.onnx");
                    silent.Answer = true;
                    if (silent.Asked.LastOrDefault() is { Danger: false } question)
                        SaveConfirm(host, question, Path.Combine(outDir, $"{n++:00}-model-change.png"));
                }
                shell.NavigateTo("check");
                Save(host, Path.Combine(outDir, $"{n:00}-check.png"));
            }
            return 0;
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(outDir, "error.txt"), ex.ToString());
            return 1;
        }
    }

    /// <summary>One model through the whole app, the way a user would go.</summary>
    private static async Task<int> RunModelAsync(ShellViewModel shell, AppServices services, ShellHost host, string outDir, string model, string? forceOutput, string prefix)
    {
        var log = new StringBuilder();
        void Note(string line)
        {
            log.AppendLine(line);
            File.WriteAllText(Path.Combine(outDir, prefix + ".txt"), log.ToString(), new UTF8Encoding(false));
        }
        string Shot(string name) => Path.Combine(outDir, $"{prefix}-{name}.png");

        // 1 모델
        shell.StartNewProject();
        Save(host, Shot("10-model-empty"));
        var modelPage = (ModelStepViewModel)shell.CurrentPage!;
        using (new FrameRecorder(host, Path.Combine(outDir, prefix + "-frames"), shell))
            await modelPage.ImportAsync(model);
        var project = shell.Project!;
        Note($"project   : {project.Id} · {project.Name}");
        Note($"preset    : {project.Preset} · task {project.Task} · numClass {project.Options.Convert.NumClass} · post {project.Options.Convert.PostProcess}");
        Note($"model     : error=[{modelPage.Error}] notes=[{string.Join(" | ", modelPage.Notes)}]");
        Save(host, Shot("11-model"));

        // 실행 방법 (mockup-run-way): a model that runs only with ONNX Runtime gets the yes the screen asks for; with
        // TOPST_SHOTS_WAY=ort a model that runs both ways is switched to ONNX Runtime
        if (modelPage.ShowAcceptOrt)
            await modelPage.AcceptOrtCommand.ExecuteAsync(null);
        else if (Environment.GetEnvironmentVariable("TOPST_SHOTS_WAY") == RunWays.Ort && modelPage.ShowWays && !modelPage.IsOrt)
            modelPage.IsOrt = true;
        if (modelPage.ShowWays)
        {
            Note($"run way   : {RunWays.Of(project.Model)} · caption [{modelPage.WaysCaption}] · next [{modelPage.WaysNextNote}]");
            Save(host, Shot("12-model-way"));
        }

        // 2 설정
        shell.NavigateTo("config");
        if (shell.CurrentPage is ConfigViewModel config)
            Note($"config    : task {project.Task} · kind locked {!config.CanChangeKind} · note [{config.KindNote}] · side [{config.GuessTitle}]");
        Save(host, Shot("20-config"));
        if (forceOutput is not null)
        {
            project.Options.Convert.ForceOutput = [.. forceOutput.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
            shell.MarkSettingsChanged();
        }

        // 3 데이터
        shell.NavigateTo("data");
        await Settle(shell);
        var data = (DataViewModel)shell.CurrentPage!;
        Note($"data      : {data.SummaryText} · test pictures {data.TestImages.Count} · warnings [{string.Join(" | ", data.Warnings)}] error=[{data.Error}]");
        Save(host, Shot("30-data"));

        // 4 빌드: one capture while the compiler runs, one at the end
        var build = shell.Build!;
        var midShot = false;
        var compile = build.Stages.First(s => s.Stage == BuildStage.Compile);
        void OnCompile(object? sender, PropertyChangedEventArgs e)
        {
            if (midShot || e.PropertyName != nameof(StageCardViewModel.IsRunning) || !compile.IsRunning)
                return;
            midShot = true;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (build.IsRunning)
                    Save(host, Shot("40-build-running"));
            };
            timer.Start();
        }
        compile.PropertyChanged += OnCompile;

        shell.NavigateTo("build");
        Save(host, Shot("39-build-before"));
        using (new FrameRecorder(host, Path.Combine(outDir, prefix + "-frames"), shell))
        {
            await shell.BuildCommand.ExecuteAsync(null);
            await Settle(shell);
        }
        Note($"build 1   : {build.StatusText} · {build.TimeText} · executed {build.ExecutedText} · reused {build.ReusedText} · memory {build.MemoryText}");
        Note($"            error=[{build.ErrorTitle}] [{build.ErrorDetail}] incompatible {build.IncompatibleLayers.Count} · cut candidates {build.CutCandidates.Count} · chosen [{string.Join(", ", build.CutCandidates.Where(c => c.IsChecked).Select(c => c.Name))}]");
        foreach (var stage in build.Stages)
            Note($"            {stage.Name,-12} {stage.ChipText,-6} {stage.TimeText,-6} {stage.Detail}");
        Save(host, Shot("41-build-done"));

        // layers the NPU cannot run: take the app's suggestion and build again, as the screen offers
        if (build.HasCutCandidates && build.CutCandidates.Any(c => c.IsChecked))
        {
            await build.ApplyCutCommand.ExecuteAsync(null);
            await Settle(shell);
            Note($"build 2   : {build.StatusText} · {build.TimeText} · executed {build.ExecutedText} · reused {build.ReusedText} · error=[{build.ErrorTitle}]");
            foreach (var stage in build.Stages)
                Note($"            {stage.Name,-12} {stage.ChipText,-6} {stage.TimeText,-6} {stage.Detail}");
            Save(host, Shot("42-build-after-cut"));
        }
        compile.PropertyChanged -= OnCompile;
        if (!build.Succeeded)
        {
            Note("stopped: the build did not succeed");
            return 2;
        }

        // a second build must reuse everything
        await shell.BuildCommand.ExecuteAsync(null);
        await Settle(shell);
        Note($"rebuild   : {build.StatusText} · executed {build.ExecutedText} · reused {build.ReusedText}");
        shell.IsLogOpen = false;

        // 5 결과
        shell.NavigateTo("result");
        await Settle(shell);
        var result = (ResultViewModel)shell.CurrentPage!;
        Note($"result    : {result.Caption} · fp32 {result.HasFp32} · callout [{result.CalloutText}]");
        foreach (var row in result.Rows)
            Note($"            {row.Name,-10} {row.ScoreText,-8} {row.DeltaText}");
        foreach (var fact in result.Facts)
            Note($"            {fact.Label}: {fact.Value}");
        Save(host, Shot("50-result"));
        if (result.HasFp32)
        {
            result.IsBoth = true;
            Save(host, Shot("51-result-both"));
            result.IsInt8 = true;
        }

        // 6 성능
        shell.NavigateTo("perf");
        var perf = (PerfViewModel)shell.CurrentPage!;
        Note($"perf      : {perf.TimeText} ms · {perf.FpsText} · memory {perf.TotalMemoryText} · ops {perf.OpsText}");
        Save(host, Shot("60-perf"));

        // 7 내보내기
        shell.NavigateTo("export");
        var export = (ExportViewModel)shell.CurrentPage!;
        Note($"export    : ways [{export.WaysText}] · caption [{export.WaysCaption}] · folder unavailable [{export.BoardFolderUnavailable}] · ort commands {export.IsOrtCommands} · slow [{export.SlowText}]");
        foreach (var row in export.Contents)
            Note($"            {row.Label}: {row.Value}");
        Save(host, Shot("70-export"));   // with the default place (내 문서\TOPST Toolkit\내보내기, TOPST_SAVE_ROOT in captures)
        export.Destination = Path.Combine(outDir, "_export");
        await export.ExportCommand.ExecuteAsync(null);
        Note($"export    : {export.ResultPath} · {export.ResultSummary} · error=[{export.Error}] · {string.Join(" · ", export.ResultFacts.Select(f => f.Label + "=" + f.Value))}");
        Save(host, Shot("71-export-done"));

        shell.NavigateCommand.Execute(shell.SettingsItem);
        Save(host, Shot("80-settings"));
        shell.NavigateCommand.Execute(shell.HomeItem);
        Save(host, Shot("90-home"));
        Note("done");
        return 0;
    }

    /// <summary>
    /// A split model in a project from before the split was found (the user's yolo26n, 2026-12-08): the model is in whole
    /// while the check says split, and the yes to ONNX Runtime may be given already. Such a model does not go on until its
    /// NPU part is cut: [ONNX Runtime으로 진행] cuts it, so does [다시 점검], and the build then makes the model (design §11).
    /// Writes <c>&lt;prefix&gt;.txt</c> with a "good"/"WRONG" line per check and "ok" or "NOT ok" last.
    /// <c>TOPST_SHOTS_BUILD=0</c> leaves the build out (the pictures of step 1 at another window size).
    /// </summary>
    private static async Task<int> LateSplitAsync(ShellViewModel shell, AppServices services, ShellHost host, string outDir, string model, string prefix)
    {
        var log = new StringBuilder();
        var wrong = 0;
        void Note(string line)
        {
            log.AppendLine(line);
            File.WriteAllText(Path.Combine(outDir, prefix + ".txt"), log.ToString(), new UTF8Encoding(false));
        }
        void Expect(bool ok, string what)
        {
            if (!ok)
                wrong++;
            Note((ok ? "good : " : "WRONG: ") + what);
        }
        string Shot(string name) => Path.Combine(outDir, $"{prefix}-{name}.png");
        var withBuild = Environment.GetEnvironmentVariable("TOPST_SHOTS_BUILD") != "0";

        shell.StartNewProject();
        var page = (ModelStepViewModel)shell.CurrentPage!;
        await page.ImportAsync(model);
        var project = shell.Project!;
        var importer = new ModelImporter(services.Projects, services.Engine);
        var nodes = project.Model?.Check?.Proposal?.Nodes ?? [];
        bool CutAtCheck(ProjectModel m) => m.Cut is { Split: true, By: "app" } c && c.Nodes.ToHashSet(StringComparer.Ordinal).SetEquals(nodes);
        void State(string label)
        {
            var m = project.Model!;
            Note($"{label,-10}: staged {m.Staged} · cut {(m.Cut is { } c ? $"by {c.By} split {c.Split} [{string.Join(", ", c.Nodes)}]" : "none")} · preset {project.Preset} · way {RunWays.Of(m)} (picked {m.RunWay})");
            Note($"            needs cut {RunWays.NeedsSplitCut(m)} · needs way {m.NeedsWay} · ready {m.IsReady} · built {project.Headline.IsBuilt} · step 1 {shell.Steps[0].State} · step 2 open {shell.Steps[1].IsEnabled} · build {shell.BuildCommand.CanExecute(null)}");
            Note($"            card: accept {page.ShowAcceptOrt} · caption [{page.WaysCaption}] · next [{page.WaysNextNote}]");
            Note($"            error [{page.Error}] · notes [{string.Join(" | ", page.Notes)}]");
        }
        // the project as the user's was: the model in whole and the check split (a build record kept when asked)
        async Task MakeOld(string? way, bool keepBuild)
        {
            var headline = project.Headline;
            var steps = project.Steps.ToList();
            await importer.CutAsync(project, []);
            project.Model!.RunWay = way;
            if (keepBuild)
            {
                project.Headline = headline;
                foreach (var (key, step) in steps)
                    project.Steps[key] = step;
            }
            services.Projects.Save(project);
            page.OnShown();
            shell.OnProjectChanged();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
        // the way card's buttons and the line beside them, below the fold of a small window: the left column at its end
        async Task SaveEnd(string name)
        {
            if (FindWhere<System.Windows.Controls.ScrollViewer>(host, s => System.Windows.Controls.Grid.GetColumn(s) == 0 && s.ScrollableHeight > 0) is not { } main)
                return;
            main.ScrollToEnd();
            await Settle(shell);
            Save(host, Shot(name));
            main.ScrollToHome();
            await Settle(shell);
        }

        Note($"project   : {project.Id} · {project.Name} · check {project.Model?.Check?.Outcome} · proposal [{string.Join(", ", nodes)}]");
        State("imported");
        Expect(project.Model is { } brought && CutAtCheck(brought) && !RunWays.NeedsSplitCut(brought), "a split model is cut on the way in, as before");

        // ① the user's project: the model in whole, the check split, the yes given — nothing goes on, the card asks again
        await MakeOld(RunWays.Ort, keepBuild: false);
        State("old");
        var old = project.Model!;
        Expect(old.Cut is null && RunWays.NeedsSplitCut(old) && old.NeedsWay && !old.IsReady && RunWays.Of(old) is null, "the old project does not go on while its NPU part is not cut");
        Expect(!shell.Steps[1].IsEnabled && !shell.BuildCommand.CanExecute(null), "steps 2-7 and [빌드] are closed");
        Expect(page.ShowAcceptOrt && page.WaysCaption.Contains("아직 떼어 내지 않았어요") && page.WaysNextNote.StartsWith("누르면"), "the card asks for the yes again and says that it cuts first");
        Save(host, Shot("1-old"));
        await SaveEnd("1b-old-end");
        // a build anyway (the CLI, or anything else that builds) stops before the toolkit gets the whole model
        if (services.Engine is { } engine)
        {
            var refused = await new ProjectBuilder(engine, services.Projects).BuildAsync(project);
            Note($"builder   : error [{refused.Error?.Title}] [{refused.Error?.Detail}] stage {refused.FailedStage}");
            Expect(refused.Error is { } e && e.Title.Contains("떼어 내지 않았어요") && refused.FailedStage == BuildStage.Compatibility && !project.Headline.IsBuilt,
                "the build stops at once and says what to press");
        }

        // ② [ONNX Runtime으로 진행]: the NPU part is cut first, then the way is ONNX Runtime
        await page.AcceptOrtCommand.ExecuteAsync(null);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        State("yes");
        var yes = project.Model!;
        Expect(CutAtCheck(yes) && !RunWays.NeedsSplitCut(yes), "the yes cut the NPU part at the check's operators");
        Expect(RunWays.Of(yes) == RunWays.Ort && yes.IsReady && project.Preset == "generic-unknown", "ONNX Runtime is the way, the settings are a split model's (기타)");
        Expect(shell.Steps[1].IsEnabled && shell.BuildCommand.CanExecute(null) && page.Error.Length == 0, "steps 2-7 and [빌드] are open");
        Save(host, Shot("2-yes"));

        if (withBuild)
        {
            // ③ the build: the NPU part and the ONNX Runtime model
            shell.NavigateTo("build");
            await Settle(shell);
            var build = shell.Build!;
            await shell.BuildCommand.ExecuteAsync(null);
            await Settle(shell);
            Note($"build     : {build.StatusText} · {build.TimeText} · error [{build.ErrorTitle}] [{build.ErrorDetail}]");
            foreach (var stage in build.Stages)
                Note($"            {stage.Name,-12} {stage.ChipText,-6} {stage.TimeText,-6} {stage.Detail}");
            var ortMade = project.Steps.TryGetValue(ProjectBuilder.OrtStep, out var made) && made.Status == "done";
            Expect(project.Headline.IsBuilt && string.IsNullOrEmpty(build.ErrorTitle) && ortMade, "the build made the NPU part and the ONNX Runtime model");
            Save(host, Shot("3-build"));

            // ④ [다시 점검] on a project cut as the check says: nothing is cut again, the build stays
            shell.NavigateTo("model");
            await Settle(shell);
            page = (ModelStepViewModel)shell.CurrentPage!;
            var staged = project.Model!.Staged;
            await page.RecheckCommand.ExecuteAsync(null);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            State("recheck");
            Expect(project.Model!.Staged == staged && CutAtCheck(project.Model) && project.Headline.IsBuilt && RunWays.Of(project.Model) == RunWays.Ort && page.Notes.Count == 0,
                "[다시 점검] keeps a cut that matches the check, and the build");
        }

        // ⑤ [다시 점검] on the old project (built whole once, no yes yet): the NPU part is cut right away, the build is gone
        await MakeOld(null, keepBuild: withBuild);
        State("old again");
        await page.RecheckCommand.ExecuteAsync(null);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        State("rechecked");
        var rechecked = project.Model!;
        Expect(CutAtCheck(rechecked) && !RunWays.NeedsSplitCut(rechecked) && project.Preset == "generic-unknown", "[다시 점검] cut the NPU part right away");
        Expect(!project.Headline.IsBuilt && (!withBuild || page.Notes.Any(n => n.Contains("다시 빌드해 주세요"))), "the earlier build no longer counts, and the note says so");
        Expect(page.ShowAcceptOrt && page.WaysNextNote == "정하기 전에는 다음 단계로 갈 수 없습니다" && !shell.BuildCommand.CanExecute(null), "the card asks for the yes as for a model brought in split");
        Save(host, Shot("4-rechecked"));
        await SaveEnd("4b-rechecked-end");
        await page.AcceptOrtCommand.ExecuteAsync(null);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        State("yes again");
        Expect(project.Model!.Staged == rechecked.Staged && RunWays.Of(project.Model) == RunWays.Ort && shell.BuildCommand.CanExecute(null), "the yes then only picks the way");
        Save(host, Shot("5-yes-again"));

        Note(wrong == 0 ? "ok" : $"NOT ok ({wrong})");
        return wrong == 0 ? 0 : 2;
    }

    /// <summary>Check first: step 1 right after a model came in, and the graph where the cut is seen and chosen.</summary>
    private static async Task<int> CheckModelAsync(ShellViewModel shell, ShellHost host, string outDir, string model, string prefix)
    {
        var log = new StringBuilder();
        void Note(string line)
        {
            log.AppendLine(line);
            File.WriteAllText(Path.Combine(outDir, prefix + ".txt"), log.ToString(), new UTF8Encoding(false));
        }
        string Shot(string name) => Path.Combine(outDir, $"{prefix}-{name}.png");

        shell.StartNewProject();
        var page = (ModelStepViewModel)shell.CurrentPage!;
        await page.ImportAsync(model);
        var project = shell.Project!;
        var check = project.Model?.Check;
        Note($"project   : {project.Id} · {project.Name} · preset {project.Preset} · staged {project.Model?.Staged} · original {project.Model?.Original}");
        Note($"check     : {check?.Outcome} ({check?.BlockedReason}) · {check?.ElapsedSec} s · layers {check?.Layers.Count}/{check?.TotalLayers} · ops {check?.Ops} · blocked {check?.BlockedOps} · error [{check?.ErrorTitle}]");
        Note($"proposal  : {check?.Proposal?.Kind} decoder {check?.Proposal?.Decoder} [{string.Join(", ", check?.Proposal?.Nodes ?? [])}]");
        Note($"cut       : by {project.Model?.Cut?.By} decoder {project.Model?.Cut?.Decoder} kept {project.Model?.Cut?.KeptOps} away {project.Model?.Cut?.AwayOps}");
        Note($"card      : chip [{page.CheckChipText}] state [{page.StateChipText}] strip {page.StripMode} [{page.StripRunText} | {page.StripCutText} | {page.StripTailText}] ticks {page.StripTicks.Count}");
        Note($"            tiles [{string.Join(" | ", page.Tiles.Select(t => $"{t.Label}: {t.Value} ({t.Note})"))}]");
        Note($"            message [{page.CheckMessageTitle}] next {page.CanGoNext} [{page.NextNote}] graph {page.CanOpenGraph} [{page.GraphButtonText}]");
        Note($"            guess [{page.GuessTitle}] [{page.GuessReason}] error [{page.Error}] notes [{string.Join(" | ", page.Notes)}]");
        Note($"            after [{string.Join(" | ", page.After.Select(f => f.Label + "=" + f.Value))}] bad [{string.Join(" | ", page.BadLayers.Select(b => b.Type + ": " + b.Reason))}]");
        Note($"            file [{page.FileName} · {page.FileSummary}] origin [{page.FileOrigin}] bad list shown {page.HasBadLayers}");
        void Ways(string label)
        {
            Note($"{label,-10}: shown {page.ShowWays} caption [{page.WaysCaption}] note [{page.WaysNote}] way {RunWays.Of(project.Model)} (picked {project.Model?.RunWay}, recommended {(project.Model is { } m ? RunWays.Recommended(m) : null)})");
            Note($"            basic {page.IsBasic}/{page.CanChooseBasic} [{page.BasicBadge}] [{page.BasicText}] lines [{string.Join(" | ", page.BasicLines.Select(l => l.Label + "=" + l.Value))}]");
            Note($"            ort {page.IsOrt} [{page.OrtBadge}] offer {page.OrtIsOffer} [{page.OrtText}] lines [{string.Join(" | ", page.OrtLines.Select(l => l.Label + "=" + l.Value))}] slow [{page.OrtSlowText}]");
            Note($"            next {page.CanGoNext} [{page.NextText}] [{page.WaysNextNote}] accept {page.ShowAcceptOrt} title graph {page.ShowTitleGraph} [{page.GraphButtonText}]");
            Note($"            guess [{page.GuessTitle}] [{page.GuessReason}] after [{page.AfterTitle}: {string.Join(" | ", page.After.Select(f => f.Label + "=" + f.Value + (f.Sub.Length > 0 ? " (" + f.Sub + ")" : "")))}]");
            Note($"            ort facts [{string.Join(" | ", page.OrtFacts.Select(f => f.Label + "=" + f.Value + (f.Sub.Length > 0 ? " (" + f.Sub + ")" : "")))}] changes {page.Changes.Count} bad list {page.HasBadLayers} [{page.BadLayersTitle}]");
            Note($"            compare [{page.CompareTitle}] [{page.CompareText}] [{string.Join(" | ", page.Compare.Select(f => f.Label + "=" + f.Value))}] [{page.CompareNote}] slow [{page.SlowTitle}] [{page.SlowText}]");
            Note($"            board note {page.ShowBoardNote} {page.BoardNoteKind} [{page.BoardNoteText}] · caption [{shell.ProjectCaption}] · step 1 {shell.Steps[0].State} · step 2 open {shell.Steps[1].IsEnabled} · build {shell.BuildCommand.CanExecute(null)}");
        }
        Ways("ways");
        Save(host, Shot("1-model"));
        if (page.ShowWays)
        {
            // the other way as the user picks it (for a split model: the yes to ONNX Runtime), then back
            var first = RunWays.Of(project.Model);
            if (page.ShowAcceptOrt)
                await page.AcceptOrtCommand.ExecuteAsync(null);
            else if (page.IsBasic)
                page.IsOrt = true;
            else
                page.IsBasic = true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Ways("picked");
            Save(host, Shot("1b-model-way"));
            if (first == RunWays.Basic)
                page.IsBasic = true;
            else if (first == RunWays.Ort)
                page.IsOrt = true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Note($"back      : way {RunWays.Of(project.Model)} (picked {project.Model?.RunWay})");
        }
        if (!page.CanOpenGraph)
        {
            Note("no graph for this model");
            return 0;
        }

        // the graph as it opens
        page.OpenGraphCommand.Execute(null);
        var graph = (GraphCutViewModel)shell.CurrentPage!;
        await graph.Ready;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        void Describe(string label) =>
            Note($"{label,-10}: chip [{graph.ChipText}] {graph.KeptLabel} {graph.KeptText} · {graph.AwayLabel} {graph.AwayText} · bad [{graph.BadChipText}] · cuts {graph.Cuts.Count} " +
                 $"· verdict [{graph.VerdictTitle}] [{graph.VerdictNote}] · zone [{graph.ZoneTitle}] · apply {graph.CanApply} · suggest {graph.CanSuggest} [{graph.SuggestText}]");
        Note($"graph     : loaded {graph.HasGraph} [{graph.Message}] locked {graph.Locked} rows {graph.Layout?.Rows} boxes {graph.Layout?.Boxes.Count} size {graph.Layout?.Width:0}×{graph.Layout?.Height:0}");
        Describe("as opened");
        Save(host, Shot("2-graph"));
        if (!graph.HasGraph)
            return 0;

        // clicks on the drawing itself: the same hit test and commands as the mouse
        if (Find<Controls.GraphView>(host) is { } view && graph.Layout is { } placed)
        {
            Point Centre(Core.Projects.PlacedBox box) => new(box.CenterX, box.Y + box.Height / 2);
            var cutsBefore = graph.Cuts.Count;
            if (!graph.Locked && placed.Boxes.FirstOrDefault(b => b.Node is { State: "ok" }) is { } runnable)
            {
                view.ClickAt(Centre(runnable));
                var afterOne = graph.Cuts.Count;
                view.ClickAt(Centre(runnable));
                Note($"click     : on {runnable.Node!.Name}: cuts {cutsBefore} → {afterOne} → {graph.Cuts.Count}");
            }
            if (placed.Boxes.FirstOrDefault(b => b.Node is { State: "bad" }) is { } broken)
            {
                view.ClickAt(Centre(broken));
                Note($"click     : on {broken.Node!.Name}: note [{graph.PopTitle}] cuts {graph.Cuts.Count}");
                view.ClickAt(new Point(2, 2)); // empty space closes the note
                Note($"click     : on empty space: note [{graph.PopTitle}]");
            }
        }
        else
        {
            Note("click     : the drawing was not found");
        }

        // an operator that cannot run: why
        if (graph.Bads.FirstOrDefault() is { } firstBad)
        {
            graph.FocusCommand.Execute(firstBad);
            Note($"picked    : [{graph.PopTitle}] [{graph.PopName}] [{graph.PopBody}]");
            Save(host, Shot("3-graph-why"));
            graph.ClearPickCommand.Execute(null);
        }
        if (graph.Locked)
            return 0;

        // without any cut, then with the app's suggestion
        foreach (var row in graph.Cuts.ToList())
            graph.RemoveCutCommand.Execute(row);
        Describe("no cut");
        Save(host, Shot("4-graph-no-cut"));
        if (graph.SuggestCommand.CanExecute(null))
        {
            graph.SuggestCommand.Execute(null);
            Describe("suggested");
            Save(host, Shot("5-graph-suggested"));
            // one cut less: the rest still works, but no known box maths fits any more
            if (graph.Cuts.Count > 1)
            {
                graph.RemoveCutCommand.Execute(graph.Cuts[0]);
                Describe("one less");
                Save(host, Shot("6-graph-one-less"));
                graph.SuggestCommand.Execute(null);
            }
        }

        // "이대로 사용": the cut is made (or kept) and step 1 shows what is in the project now
        if (graph.CanApply)
        {
            await graph.ApplyCommand.ExecuteAsync(null);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var after = shell.CurrentPage as ModelStepViewModel;
            Note($"applied   : staged {project.Model?.Staged} · prepared {project.Model?.Prepared} · preset {project.Preset} · cut by {project.Model?.Cut?.By} decoder {project.Model?.Cut?.Decoder} " +
                 $"kept {project.Model?.Cut?.KeptOps} away {project.Model?.Cut?.AwayOps} · post {project.Options.Convert.PostProcess}");
            Note($"            card chip [{after?.CheckChipText}] tiles [{string.Join(" | ", after?.Tiles.Select(t => $"{t.Value} ({t.Note})") ?? [])}] next {after?.CanGoNext} error [{after?.Error}] notes [{string.Join(" | ", after?.Notes ?? [])}]");
            Save(host, Shot("7-model-after"));
        }
        Note("done");
        return 0;
    }

    /// <summary>The screens of a project that is already built, as they look when it is opened again.</summary>
    private static async Task<int> ReopenAsync(ShellViewModel shell, AppServices services, ShellHost host, string outDir, string projectId, string prefix)
    {
        var project = services.Projects.Load(projectId) ?? throw new FileNotFoundException("no such project in the capture workspace", projectId);
        string Shot(string name) => Path.Combine(outDir, $"{prefix}-{name}.png");
        shell.OpenProject(project);
        // a project that holds an exported YOLOv8 as it is: press "지금 준비하기" as the user would
        shell.NavigateTo("model");
        if (shell.CurrentPage is ModelStepViewModel { CanPrepare: true } unprepared)
        {
            Save(host, Shot("open-model-unprepared"));
            await unprepared.PrepareCommand.ExecuteAsync(null);
            File.WriteAllText(Path.Combine(outDir, prefix + "-prepare.txt"),
                $"prepared={project.Model?.Prepared} preset={project.Preset} staged={project.Model?.Staged} post={project.Options.Convert.PostProcess} " +
                $"source={project.Model?.Source} error=[{unprepared.Error}] notes=[{string.Join(" | ", unprepared.Notes)}]");
        }
        // a project from before the check existed: press "지금 점검하기" as the user would
        if (shell.CurrentPage is ModelStepViewModel { ShowRecheck: true } unchecked_ && project.Model?.Check is null)
        {
            Save(host, Shot("open-model-unchecked"));
            await unchecked_.RecheckCommand.ExecuteAsync(null);
            File.WriteAllText(Path.Combine(outDir, prefix + "-recheck.txt"),
                $"outcome={project.Model?.Check?.Outcome} layers={project.Model?.Check?.Layers.Count}/{project.Model?.Check?.TotalLayers} ops={project.Model?.Check?.Ops} " +
                $"chip=[{unchecked_.CheckChipText}] strip=[{unchecked_.StripRunText}] error=[{unchecked_.Error}] staged={project.Model?.Staged} preset={project.Preset}");
        }
        foreach (var step in shell.Steps)
        {
            shell.NavigateCommand.Execute(step);
            await Settle(shell);
            Save(host, Shot("open-" + step.Key));
            // TOPST_SHOTS_EXPORT=ort: 7 내보내기 with the model for ONNX Runtime picked as well, written for real into
            // <out>\_export, and what the page shows afterwards (design §11 "ONNX Runtime으로 쓰기")
            if (shell.CurrentPage is ExportViewModel { CanExport: true } export && Environment.GetEnvironmentVariable("TOPST_SHOTS_EXPORT") == "ort")
            {
                var notes = new StringBuilder($"can pick ort={export.CanPickOrt} [{export.OrtUnavailable}]\n");
                export.WithOrtModel = true;
                Save(host, Shot("open-export-ort"));
                export.IsOrtCommands = true;
                Save(host, Shot("open-export-ort-commands"));
                export.Destination = Path.Combine(outDir, "_export");
                await export.ExportCommand.ExecuteAsync(null);
                notes.Append($"{export.ResultPath} · {export.ResultSummary} · error=[{export.Error}] · {string.Join(" · ", export.ResultFacts.Select(f => f.Label + "=" + f.Value))}\n");
                notes.Append($"snippet=[{export.OrtSnippet}]\nio=[{string.Join(" | ", export.OrtIo.Select(r => r.Kind + " " + r.Name + " " + r.Text + r.Detail))}]\nhelp=[{export.OrtInputHelp}]\n");
                Save(host, Shot("open-export-ort-done"));
                export.WithBoardFolder = false;
                notes.Append($"only ort: ways=[{export.WaysText}] contents=[{string.Join(" | ", export.Contents.Select(f => f.Label.Trim()))}]\n");
                Save(host, Shot("open-export-ort-only"));
                export.WithOrtModel = false;
                notes.Append($"nothing picked: can export={export.CanExport} ways=[{export.WaysText}]\n");
                Save(host, Shot("open-export-none"));
                export.WithBoardFolder = true;
                File.WriteAllText(Path.Combine(outDir, prefix + "-export.txt"), notes.ToString());
            }
            if (shell.CurrentPage is ResultViewModel { HasFp32: true } result)
            {
                result.IsBoth = true;
                Save(host, Shot("open-result-both"));
                result.IsFp32 = true;
                Save(host, Shot("open-result-fp32"));
                result.IsInt8 = true;
            }
        }
        shell.NavigateCommand.Execute(shell.HomeItem);
        Save(host, Shot("open-home"));
        return 0;
    }

    /// <summary>
    /// <c>--components</c> (design D12): the components page with the real installer, into the folder TOPST_COMPONENTS_ROOT
    /// names — the setup screen, the install while it runs, the end (done or stopped), and 설정 › 구성 요소. Writes
    /// <c>&lt;prefix&gt;.txt</c>. With TOPST_COMPONENTS_CATALOG pointing at a catalog with a wrong hash it shows the failure screen.
    /// </summary>
    private static async Task<int> ComponentsAsync(ShellViewModel shell, AppServices services, ShellHost host, string outDir, string prefix)
    {
        string Shot(string name) => Path.Combine(outDir, $"{prefix}-{name}.png");
        var c = shell.Components;
        var log = new StringBuilder();
        void Note(string line) => log.AppendLine($"{DateTime.Now:HH:mm:ss} {line}");
        Note($"root={c.Location} engine={(services.Engine is null ? "none" : services.EngineLayout!.RuntimeRoot)} problem=[{c.Problem}]");
        foreach (var row in c.Rows)
            Note($"row {row.Id}: source={row.Source} selected={row.IsSelected} download={row.DownloadText} contents=[{row.Contents}]");

        shell.NavigateTo("home");
        await Settle(shell);
        Note($"home page: {shell.CurrentPage?.GetType().Name} phase={c.Phase} title=[{c.SetupTitle}] total={c.DownloadTotal} disk={c.DiskAfter} during={c.DiskDuring} time={c.TimeText}");
        Save(host, Shot("1-setup"));
        Note($"install enabled before consent: {c.InstallCommand.CanExecute(null)}");
        c.Agreed = true;
        Note($"install enabled after consent: {c.InstallCommand.CanExecute(null)}");

        var install = c.InstallCommand.ExecuteAsync(null);
        var shotLines = new HashSet<string>();
        var shotDownload = false;
        while (!install.IsCompleted)
        {
            await Task.Delay(250);
            // a file that is really downloaded (not taken from components\downloads) shows a bar: "803 / 1,235 MB · 남은 시간 약 30초"
            if (!shotDownload && c.IsInstalling && c.Steps.FirstOrDefault(s => s.HasBar && s.Fraction is > 0.15 and < 0.9) is { } downloading)
            {
                shotDownload = true;
                Note($"downloading {c.CurrentTitle}: {downloading.Title} · {downloading.Detail} · {downloading.Right} · overall {c.OverallText}");
                Save(host, Shot("2-downloading"));
            }
            if (c.IsInstalling && c.CurrentLine >= 1 && shotLines.Add(c.CurrentTitle + c.CurrentLine))
            {
                Note($"installing {c.CurrentTitle} line {c.CurrentLine}: {c.Steps[c.CurrentLine].Title} · {c.Steps[c.CurrentLine].Detail} · overall {c.OverallText}");
                if (shotLines.Count == 1 || (c.CurrentTitle == c.Rows[0].Title && c.CurrentLine == 2))
                    Save(host, Shot("2-installing"));
            }
        }
        await install;
        await Settle(shell);
        Note($"end: phase={c.Phase} elapsed={c.ElapsedTotal} fail=[{c.FailTitle}] [{c.FailHeadline} {c.FailText}] detail=[{c.FailDetail}] engine={(services.Engine is null ? "none" : services.EngineLayout!.RuntimeRoot)}");
        foreach (var step in c.Steps)
            Note($"  step {step.State} {step.Title} · {step.Detail.Replace('\n', ' ')} · {step.Right}");
        Save(host, Shot(c.IsDone ? "3-done" : "3-failed"));

        shell.NavigateCommand.Execute(shell.SettingsItem);
        if (shell.CurrentPage is SettingsViewModel settings)
        {
            settings.ShowComponentsTab();
            await Settle(shell);
            foreach (var row in c.Rows)
                Note($"settings row {row.Id}: {row.StateText} {row.InstalledOn} [{row.Contents}] {row.SizeText} reinstall={row.CanReinstall} remove={row.CanRemove} install={row.CanInstall}");
            Note($"kept files {c.KeptText}");
            Save(host, Shot("4-settings"));
        }
        shell.NavigateTo("home");
        await Settle(shell);
        Note($"home afterwards: {shell.CurrentPage?.GetType().Name} caption=[{shell.EngineCaption}]");
        Save(host, Shot("5-home"));
        File.WriteAllText(Path.Combine(outDir, prefix + ".txt"), log.ToString());
        return c.IsDone ? 0 : 2;
    }

    /// <summary>
    /// The model zoo (design §5.9): the two lists, a search, a model that asks for consent, then one model prepared for
    /// real and built. Without downloads when TOPST_ZOO_SITE names the review's packages and TOPST_ZOO_RANDOM_WEIGHTS=1.
    /// </summary>
    private static async Task<int> ZooAsync(ShellViewModel shell, AppServices services, ShellHost host, string outDir, string modelId, string prefix)
    {
        string Shot(string name) => Path.Combine(outDir, $"{prefix}-{name}.png");
        var log = new StringBuilder();
        void Note(string line) => log.AppendLine($"{DateTime.Now:HH:mm:ss} {line}");
        shell.Home.Refresh();
        Save(host, Shot("0-home"));
        Note($"home: zoo card [{shell.Home.ZooCounts}]");

        shell.NavigateTo("zoo");
        await Settle(shell);
        if (shell.CurrentPage is not ZooViewModel zoo)
            throw new InvalidOperationException("the zoo page did not open");
        Note($"zoo: problem=[{zoo.Problem}] class={zoo.ClassCount} obj={zoo.ObjectCount} visible={zoo.Visible.Count} selected={zoo.Selected?.Id} " +
             $"consent={zoo.NeedsConsent} [{zoo.NeedTitle} · {zoo.NeedNote}] create={zoo.CreateAndBuildCommand.CanExecute(null)}");
        Save(host, Shot("1-obj"));
        zoo.IsClassTab = true;
        await Settle(shell);
        Note($"class tab: visible={zoo.Visible.Count} selected={zoo.Selected?.Id} filters={string.Join(", ", zoo.Filters.Select(f => f.Label + " " + f.Count))}");
        Save(host, Shot("2-class"));
        zoo.Search = "efficientnet";
        await Settle(shell);
        Note($"search efficientnet: {string.Join(", ", zoo.Visible.Take(8).Select(r => r.Display + " " + r.SizeText + " " + r.SubText))}");
        Save(host, Shot("3-search"));
        zoo.Search = "";

        var target = zoo.Visible.FirstOrDefault(r => r.Id == modelId);
        if (target is null)
        {
            zoo.IsObjectTab = true;
            await Settle(shell);
            target = zoo.Visible.FirstOrDefault(r => r.Id == modelId) ?? throw new InvalidOperationException(modelId + " is not in the catalog");
        }
        zoo.SelectCommand.Execute(target);
        await Settle(shell);
        Note($"chosen {target.Id}: [{zoo.Title}] [{zoo.About}] ms=[{zoo.MsText}] input=[{zoo.InputText}] weights=[{zoo.WeightsText}] fixes=[{zoo.FixText}] " +
             $"consent={zoo.NeedsConsent} [{zoo.NeedTitle}] before agree={zoo.CreateAndBuildCommand.CanExecute(null)}");
        Save(host, Shot("4-chosen"));
        zoo.Agreed = true;
        Note($"after agree={zoo.CreateAndBuildCommand.CanExecute(null)}");
        // a capture downloads nothing: the preparation runs with random weights, or with real ones downloaded before
        var random = Environment.GetEnvironmentVariable(ZooViewModel.RandomWeightsVariable) == "1";
        var downloaded = !random && await DownloadedZooWeightsAsync(services, target.Model) is { } file ? file : null;
        Note($"weights: {(random ? "random" : downloaded ?? "not downloaded")}");
        if (zoo.NeedsComponent || (!random && downloaded is null))
        {
            Note("no preparation: the zoo component and weights downloaded before (or TOPST_ZOO_SITE + TOPST_ZOO_RANDOM_WEIGHTS=1) are needed for it");
            File.WriteAllText(Path.Combine(outDir, prefix + ".txt"), log.ToString());
            return 0;
        }

        var create = zoo.CreateAndBuildCommand.ExecuteAsync(null);
        var shotPreparing = false;
        while (!create.IsCompleted)
        {
            await Task.Delay(200);
            if (!shotPreparing && zoo.IsPreparing && zoo.Steps.Any(s => s.State == StepState.Running && s.Plan.Keys.Contains("export")))
            {
                shotPreparing = true;
                Note($"preparing: {string.Join(" | ", zoo.Steps.Select(s => $"{s.State} {s.Title} · {s.Detail} · {s.Right}"))} · overall {zoo.OverallText}");
                Save(host, Shot("5-preparing"));
            }
        }
        await create;
        await Settle(shell);
        Note($"after: phase={zoo.Phase} fail=[{zoo.FailTitle} · {zoo.FailDetail} · {zoo.FailEvidence}] page={shell.CurrentPage?.GetType().Name} project={shell.Project?.Name} " +
             $"zoo origin={shell.Project?.Zoo?.Id} mean={string.Join("/", shell.Project?.Options.Convert.Mean ?? [])}");
        if (zoo.IsFailed)
        {
            Save(host, Shot("5-failed"));
            File.WriteAllText(Path.Combine(outDir, prefix + ".txt"), log.ToString());
            return 2;
        }
        // the build the button started
        while (shell.IsBuilding || shell.IsBusy)
            await Task.Delay(500);
        await Settle(shell);
        Note($"build: page={shell.CurrentPage?.GetType().Name} built={shell.Project?.Headline.IsBuilt} ms={shell.Project?.Headline.InferenceTimeMs}");
        Save(host, Shot("6-built"));
        shell.NavigateTo("result");
        await Settle(shell);
        Save(host, Shot("6-result"));
        // what a zoo project looks like on its own steps: the model as the zoo names it, the cut, no files to look after
        shell.NavigateTo("model");
        await Settle(shell);
        Save(host, Shot("6-model"));
        shell.NavigateTo("config");
        await Settle(shell);
        Save(host, Shot("6-config"));
        shell.NavigateCommand.Execute(shell.SettingsItem);
        if (shell.CurrentPage is SettingsViewModel settings)
        {
            settings.ShowComponentsTab();
            await Settle(shell);
            foreach (var row in shell.Components.Rows)
                Note($"settings row {row.Id}: {row.StateText} [{row.Contents}] {row.SizeText} install={row.CanInstall}");
            Save(host, Shot("7-settings"));
        }
        File.WriteAllText(Path.Combine(outDir, prefix + ".txt"), log.ToString());
        return shell.Project?.Headline.IsBuilt == true ? 0 : 3;
    }

    /// <summary>The model's weights when they are in the components folder already (checked), else null.</summary>
    private static async Task<string?> DownloadedZooWeightsAsync(AppServices services, TopstToolkit.Core.Zoo.ZooModel model)
    {
        if (services.Engine is not { } engine || TopstToolkit.Core.Zoo.ZooCatalog.Locate() is not { } catalog
            || TopstToolkit.Core.Components.ComponentCatalog.Find() is not { } components || services.ComponentsLocation is not { } root)
            return null;
        var preparer = new TopstToolkit.Core.Zoo.ZooPreparer(catalog, new TopstToolkit.Core.Components.ComponentInstaller(components, root), engine, services.Projects);
        return await preparer.DownloadedWeightsAsync(model);
    }

    /// <summary>
    /// <c>--project &lt;id&gt; --board &lt;address&gt; [--board-video &lt;file&gt;]</c> (design §5.10): the 보드 page with the real
    /// board — connect (the scan runs as on screen), status, the project's model on the board with its check pictures and
    /// the toolkit's sample pictures, a video, the board's models and a speed test, then the header pill on another page.
    /// Uses the board's NPU (allowed for the app's own runner). Writes <c>&lt;prefix&gt;.txt</c>.
    /// </summary>
    private static async Task<int> BoardAsync(ShellViewModel shell, AppServices services, ShellHost host, string outDir, string projectId,
        string boardHost, string? video, string prefix)
    {
        string Shot(string name) => Path.Combine(outDir, $"{prefix}-{name}.png");
        var log = new List<string>();
        var project = services.Projects.Load(projectId) ?? throw new FileNotFoundException("no such project in the capture workspace", projectId);
        shell.OpenProject(project);
        shell.NavigateTo("board");
        var page = (BoardViewModel)shell.CurrentPage!;
        await WaitUntil(() => !page.IsScanning, TimeSpan.FromSeconds(30));
        log.Add($"scan: [{string.Join(", ", page.Found.Select(f => $"{f.Title} {f.Caption}"))}] text=[{page.ScanText}] host=[{page.Host}]");
        if (string.IsNullOrWhiteSpace(page.Host))
            page.Host = boardHost;
        Save(host, Shot("1-connect"));

        await page.ConnectCommand.ExecuteAsync(null);
        log.Add($"connect: connected={page.IsConnected} error=[{page.ConnectError}] help=[{page.ConnectHelp}] runner={shell.Board.Agent?.RunnerVersion}");
        if (!page.IsConnected)
        {
            Save(host, Shot("1-connect-failed"));
            File.WriteAllLines(Path.Combine(outDir, prefix + ".txt"), log);
            return 1;
        }
        await Task.Delay(TimeSpan.FromSeconds(4.5)); // two status lines, so the CPU numbers are measured ones
        Save(host, Shot("2-status"));
        log.Add($"status: cpu={page.CpuValue}% npu={page.NpuValue}% mem={page.MemoryValue}% temp={page.TemperatureValue} cores=[{string.Join(" ", page.Cores.Select(c => c.Value))}] " +
                $"npus=[{string.Join(" ", page.Npus.Select(n => n.Value))}] memory=[{string.Join(" | ", page.Memory.Select(m => m.Name + " " + m.Value))}] " +
                $"temps=[{string.Join(" ", page.Temperatures.Select(t => t.Name + " " + t.Value))}] facts=[{page.NameText} | {page.OsText} | {page.DiskText} | {page.UptimeText} | {page.NetworkText}]");

        page.IsRunTab = true;
        await Settle(shell);
        Save(host, Shot("3-run-empty"));
        var pictures = services.Data.TestImages(project).ToList();
        if (services.EngineLayout is { } layout && Directory.Exists(layout.DefaultCalibrationDir))
            pictures.AddRange(Directory.GetFiles(layout.DefaultCalibrationDir).Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".png", StringComparison.OrdinalIgnoreCase)).Order().Take(4));
        await page.Run.RunPhotosAsync(pictures);
        await page.Run.Ready;
        await Settle(shell);
        Save(host, Shot("4-run-photos"));
        log.Add($"photos: error=[{page.Run.Error}] average={page.Run.AverageText} pc=[{page.Run.PcEstimateText}] target=[{page.Run.TargetTitle} · {page.Run.TargetCaption}] " +
                $"checks=[{string.Join(" | ", page.Run.Checks.Select(c => $"{c.Text} ({c.Detail})"))}] " +
                $"badges=[{string.Join(" ", page.Run.Photos.Select(p => p.Name + ":" + p.Badge))}] compare={page.Run.CompareChip} " +
                $"[{string.Join(" | ", page.Run.CompareRows.Select(r => $"{r.Name} {r.Board} {r.Pc}"))}]");
        if (page.Run.Photos.Count > 1)
        {
            page.Run.SelectPhotoCommand.Execute(page.Run.Photos[^1]);
            await page.Run.Ready;
            await Settle(shell);
            Save(host, Shot("4b-run-photo-other"));
        }
        // "결과 저장" into a folder next to the shots, as if the user picked it
        var saveDir = Directory.CreateDirectory(Path.Combine(outDir, prefix + "-saved")).FullName;
        if (services.Dialogs is SilentDialogs silent)
            silent.Folder = saveDir;
        await page.Run.SavePhotosCommand.ExecuteAsync(null);
        log.Add($"saved photos: [{page.Run.PhotoSaveText}]");

        if (video is not null)
        {
            page.Run.IsVideoMode = true;
            await page.Run.OpenVideoAsync(video);
            await Settle(shell);
            Save(host, Shot("5-video-ready"));
            var running = page.Run.RunVideoCommand.ExecuteAsync(null);
            await WaitUntil(() => running.IsCompleted || (page.Run.TotalFrames > 0 && page.Run.DoneFrames >= page.Run.TotalFrames / 2), TimeSpan.FromMinutes(3));
            Save(host, Shot("6-video-running"));
            log.Add($"video mid: {page.Run.ProgressText} speed=[{page.Run.SpeedText}] npu=[{page.Run.NpuAverageText}] remain=[{page.Run.RemainText}] temp=[{page.Run.TemperatureText}] hud=[{page.Run.HudFrame} {page.Run.HudVideoTime} {page.Run.HudCount}]");
            await running;
            await Settle(shell);
            Save(host, Shot("7-video-done"));
            log.Add($"video done: error=[{page.Run.Error}] {page.Run.ProgressText} frames={page.Run.FrameMax + 1} speed=[{page.Run.SpeedText}] npu=[{page.Run.NpuAverageText}] caption=[{page.Run.VideoCaption}]");
            page.Run.FrameIndex = page.Run.FrameMax / 3;   // the scrubber after the run
            await Settle(shell);
            Save(host, Shot("7b-video-scrub"));
            await page.Run.SaveVideoResultCommand.ExecuteAsync(null);
            log.Add($"saved video: [{page.Run.VideoSaveText}] error=[{page.Run.Error}]");
            page.Run.IsPhotoMode = true;
        }

        page.IsManageTab = true;
        await page.Manage.Ready;
        await Settle(shell);
        Save(host, Shot("8-manage"));
        await page.Manage.BenchCommand.ExecuteAsync(null);
        page.Manage.SoakOverride = TimeSpan.FromSeconds(12);
        var soak = page.Manage.StartSoakCommand.ExecuteAsync(null);
        await WaitUntil(() => soak.IsCompleted || page.Manage.SoakFraction > 0.3, TimeSpan.FromSeconds(40));
        Save(host, Shot("9-manage-soak"));
        await soak;
        await Settle(shell);
        Save(host, Shot("10-manage-done"));
        log.Add($"manage: models=[{string.Join(" | ", page.Manage.Models.Select(m => $"{m.Title} · {m.Caption}"))}] bench=[{string.Join(" | ", page.Manage.BenchRows.Select(r => r.Label + " " + r.Value))}] " +
                $"soak=[{page.Manage.SoakResult}] error=[{page.Manage.Error}]");

        // one of the board's own models, from the list
        if (page.Manage.Models.FirstOrDefault(m => !m.IsApp && m.Info.Type == "obj") is { } own)
        {
            page.Manage.RunModelCommand.Execute(own);
            await page.Run.RunPhotosAsync([services.EngineLayout!.SampleImage]);
            await page.Run.Ready;
            await Settle(shell);
            Save(host, Shot("10b-board-model"));
            log.Add($"board model: {page.Run.TargetTitle} · {page.Run.TargetCaption} error=[{page.Run.Error}] badges=[{string.Join(" ", page.Run.Photos.Select(p => p.Name + ":" + p.Badge))}] " +
                    $"boxes=[{string.Join(" | ", page.Run.Boxes.Select(b => b.Label))}]");
            page.Run.UseProjectModelCommand.Execute(null);
        }

        // a model the app put on the board from another workspace (its project is not here): the names come from its manifest
        await page.Manage.RefreshAsync();
        if (page.Manage.Models.FirstOrDefault(m => m.IsApp && m.Info.Manifest?.Project != project.Id) is { } other)
        {
            page.Manage.RunModelCommand.Execute(other);
            await page.Run.RunPhotosAsync([services.EngineLayout!.SampleImage]);
            await page.Run.Ready;
            await Settle(shell);
            Save(host, Shot("10c-other-model"));
            log.Add($"other app model: {page.Run.TargetTitle} · {page.Run.TargetCaption} labels={other.Info.Manifest?.Labels?.Count} error=[{page.Run.Error}] " +
                    $"boxes=[{string.Join(" | ", page.Run.Boxes.Select(b => b.Label))}]");
            if (video is not null)
            {
                page.Run.IsVideoMode = true;
                await page.Run.OpenVideoAsync(video);
                await page.Run.RunVideoCommand.ExecuteAsync(null);
                await Settle(shell);
                Save(host, Shot("10d-other-model-video"));
                log.Add($"other app model video: error=[{page.Run.Error}] {page.Run.ProgressText} caption=[{page.Run.VideoCaption}] speed=[{page.Run.SpeedText}] " +
                        $"hud=[{page.Run.HudFrame} {page.Run.HudVideoTime} {page.Run.HudCount}] boxes=[{string.Join(" | ", page.Run.VideoBoxes.Select(b => b.Label))}]");
                page.Run.IsPhotoMode = true;
            }
            page.Run.UseProjectModelCommand.Execute(null);
        }

        // the status tab after all of the above: the last minutes as graphs, with what ran (design §5.10 "지난 몇 분 그래프")
        page.IsStatusTab = true;
        await Task.Delay(TimeSpan.FromSeconds(2.5)); // one more status line after the last run
        await Settle(shell);
        Save(host, Shot("10e-status-graphs"));
        if (page.CpuTrend is { Times.Count: > 20 } cpu)
        {
            page.HoverTime = cpu.Times[^16];         // the hairline half a minute back, on all four graphs
            await Settle(shell);
            Save(host, Shot("10f-status-hairline"));
            page.HoverTime = null;
        }
        page.IsLastMinute = true;
        await Settle(shell);
        Save(host, Shot("10g-status-1min"));
        page.IsLastFiveMinutes = true;
        var history = shell.Board.History;
        log.Add($"graphs: samples={history.Samples.Count} over {(history.Samples.Count > 1 ? history.Samples[^1].At - history.Samples[0].At : TimeSpan.Zero):m\\:ss} " +
                $"runs=[{string.Join(" | ", history.Spans.Select(s => $"{s.Label} {((s.To ?? DateTimeOffset.Now) - s.From).TotalSeconds:0} s"))}] " +
                $"now=[CPU {page.CpuNow} · NPU {page.Npu0Now} / {page.Npu1Now} · 메모리 {page.BoardMemoryNow} / {page.NpuMemoryNow} · 온도 {page.TemperatureNow}]");
        await page.SaveHistoryCommand.ExecuteAsync(null);  // "기록 저장" into the saved folder next to the shots
        log.Add($"saved history: [{page.HistorySaveText}]");

        shell.NavigateTo("result");
        await Settle(shell);
        Save(host, Shot("11-pill"));
        await shell.Board.DisconnectAsync();
        shell.NavigateTo("board");
        await Settle(shell);
        Save(host, Shot("12-disconnected"));
        shell.FlushLog();
        log.AddRange(shell.Log.Select(l => "log: " + l.Text));
        File.WriteAllLines(Path.Combine(outDir, prefix + ".txt"), log);
        return 0;
    }

    /// <summary>
    /// <c>--project &lt;id&gt; --board &lt;address&gt; --board-send &lt;/tmp/folder&gt;</c>: [보드로 보내기] of 7 내보내기 with the
    /// real board, into a folder under /tmp only (the capture refuses any other place: the user's home on the board is
    /// where the app sends for real, and a test does not write there). Without a board (no button), with it (the button
    /// and its line), the folder of the card sent and checked on the board file by file (SHA-256), sent again over a
    /// changed file and next to a file of the board's own (the changed one is replaced, the other stays), the other
    /// way's folder when the project has both, the connection ending (no button), and the test's folder removed from
    /// the board at the end. Writes <c>&lt;prefix&gt;.txt</c>, its last line "ok" or "NOT ok".
    /// </summary>
    private static async Task<int> BoardSendAsync(ShellViewModel shell, AppServices services, ShellHost host, string outDir, string projectId,
        string boardHost, string into, string prefix)
    {
        if (!into.StartsWith("/tmp/", StringComparison.Ordinal) || into.TrimEnd('/').Length <= "/tmp".Length || into.Contains("..", StringComparison.Ordinal)
            || into.Contains('\'') || into.Contains(' '))
            throw new ArgumentException("--board-send sends into a folder under /tmp/ only", nameof(into));
        into = into.TrimEnd('/');
        string Shot(string name) => Path.Combine(outDir, $"{prefix}-{name}.png");
        var log = new List<string>();
        var good = true;
        var board = shell.Board;
        var cleaned = false;
        void Check(string what, bool holds)
        {
            log.Add((holds ? "good: " : "WRONG: ") + what);
            good &= holds;
        }
        async Task CleanAsync()
        {
            if (cleaned || board.Ssh is not { } ssh)
                return;
            try
            {
                var gone = await ssh.RunAsync($"rm -rf {SshClient.Quote(into)} && test ! -e {SshClient.Quote(into)} && echo gone");
                log.Add("board cleaned: " + gone.StdOut.Trim());
                cleaned = gone.StdOut.Contains("gone", StringComparison.Ordinal);
                Check("the test's folder is gone from the board", cleaned);
            }
            catch (BoardException e)
            {
                Check("the test's folder is gone from the board: " + e.Message, false);
            }
        }
        async Task<int> End()
        {
            await CleanAsync();
            shell.FlushLog();
            log.AddRange(shell.Log.Select(l => "log: " + l.Text));
            if (board.IsConnected)
                await board.DisconnectAsync();
            log.Add(good ? "ok" : "NOT ok");
            File.WriteAllLines(Path.Combine(outDir, prefix + ".txt"), log);
            return good ? 0 : 1;
        }
        // the files of a folder on the PC are on the board, byte for byte (the board may have more)
        async Task<bool> SameOnBoard(string local, string remote)
        {
            var mine = Directory.EnumerateFiles(local, "*", SearchOption.AllDirectories).ToDictionary(
                f => "./" + Path.GetRelativePath(local, f).Replace('\\', '/'),
                f => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f))).ToLowerInvariant(), StringComparer.Ordinal);
            var listed = await board.Ssh!.RunAsync($"cd {SshClient.Quote(remote)} && find . -type f -exec sha256sum {{}} +");
            var theirs = listed.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Split("  ", 2)).Where(p => p.Length == 2).ToDictionary(p => p[1].Trim(), p => p[0].Trim(), StringComparer.Ordinal);
            var missing = mine.Where(m => !theirs.TryGetValue(m.Key, out var hash) || hash != m.Value).Select(m => m.Key).ToList();
            log.Add($"  {remote}: {mine.Count} files of the PC, {theirs.Count} on the board" + (missing.Count > 0 ? ", not the same: " + string.Join(", ", missing) : ""));
            return mine.Count > 0 && missing.Count == 0;
        }

        var project = services.Projects.Load(projectId) ?? throw new FileNotFoundException("no such project in the capture workspace", projectId);
        shell.OpenProject(project);
        shell.NavigateTo("export");
        await Settle(shell);
        if (shell.CurrentPage is not ExportViewModel export)
        {
            Check("7 내보내기 opens for this project", false);
            return await End();
        }
        export.SendInto = into;
        export.Destination = Path.Combine(outDir, "_export");
        string State() => $"connected={export.BoardConnected} can send={export.CanSend} ort commands={export.IsOrtCommands} note=[{export.SendNote}] " +
                          $"sent=[{export.SentText}] [{export.SentDetail}] error=[{export.SendError}] export error=[{export.Error}]";

        // 1: no board, no button
        Save(host, Shot("1-no-board"));
        log.Add("no board: " + State());
        Check("without a board there is no button", !export.BoardConnected && !export.CanSend);

        // 2: a board connected while the page shows: the button and what it does
        try
        {
            await board.ConnectAsync(new BoardTarget(boardHost));
        }
        catch (BoardException e)
        {
            log.Add("connect: " + e.Message);
        }
        if (!board.IsConnected)
        {
            Check("the board answers (nothing more done)", false);
            return await End();
        }
        await Settle(shell);
        Save(host, Shot("2-connected"));
        log.Add("connected: " + State());
        Check("with a board the button shows and can be pressed, its line says where", export.BoardConnected && export.CanSend && export.SendNote.Contains(into + "에"));

        // 3: the folder of the card goes to the board
        async Task<bool> SendAndCheck(string name)
        {
            var folder = export.IsOrtCommands ? BoardPackager.OrtFolder : export.BoardFolderName;
            await export.SendToBoardCommand.ExecuteAsync(null);
            await Settle(shell);
            Save(host, Shot(name));
            log.Add($"{name}: " + State());
            var remote = into + "/" + folder;
            Check($"{folder}: the line says where it went", export.SentText == "보냈어요 · " + remote && export.SendError.Length == 0 && !export.IsBusy);
            var same = export.ResultPath.Length > 0 && await SameOnBoard(Path.Combine(export.ResultPath, folder), remote);
            Check($"{folder}: every file on the board is the PC's", same);
            return same;
        }
        if (!await SendAndCheck("3-sent"))
            return await End();

        // 4: again, over a changed file and next to a file of the board's own: the one is replaced, the other stays
        var shown = into + "/" + (export.IsOrtCommands ? BoardPackager.OrtFolder : export.BoardFolderName);
        var first = Directory.EnumerateFiles(Path.Combine(export.ResultPath, Path.GetFileName(shown))).Select(Path.GetFileName).Order(StringComparer.Ordinal).First()!;
        await board.Ssh!.RunAsync($"echo changed > {SshClient.Quote(shown + "/" + first)} && echo mine > {SshClient.Quote(shown + "/board-own.txt")}");
        await SendAndCheck("4-sent-again");
        var own = await board.Ssh!.RunAsync($"cat {SshClient.Quote(shown + "/board-own.txt")}");
        Check("a file of the board's own in that folder stays", own.StdOut.Trim() == "mine");

        // 5: the other way's folder, when the project has both
        if (export.CanPickBoardFolder && export.CanPickOrt)
        {
            var wasOrt = export.IsOrtCommands;
            (export.WithBoardFolder, export.WithOrtModel) = (true, true);
            export.IsOrtCommands = !wasOrt;
            await Settle(shell);
            Check("another folder shown: what was said of the last one goes", export.SentText.Length == 0);
            await SendAndCheck("5-other-way");
        }
        else
            log.Add("one way only for this project: no second folder");

        // 6: the connection ends while the page shows: no button, nothing said of a send
        await CleanAsync();
        await board.DisconnectAsync();
        await Settle(shell);
        Save(host, Shot("6-disconnected"));
        log.Add("disconnected: " + State());
        Check("without the connection the button goes", !export.BoardConnected && !export.CanSend && export.SentText.Length == 0);
        return await End();
    }

    /// <summary>
    /// <c>--project &lt;id&gt; --board &lt;address&gt; --board-export</c>: the line of 7 내보내기 about the connected board,
    /// under the ONNX Runtime commands (docs/mockups/mockup-onnxruntime.html ①: "연결된 보드(…)에 ONNX Runtime이 없어요.
    /// 보드 › 유틸리티에서 설치"), with the real board. Without a board (what any board needs, and the link: the board
    /// page asks to connect first and shows 유틸리티 right after), with the board (what it has), a board without ONNX
    /// Runtime (made up inside the app: nothing on the board changes) and its link, after the connection ended, and a
    /// connection nobody asked yet (the page asks the board itself). It only reads the board: nothing is put on it and
    /// nothing runs on its NPU. Writes <c>&lt;prefix&gt;.txt</c>, its last line "ok" or "NOT ok".
    /// </summary>
    private static async Task<int> BoardExportAsync(ShellViewModel shell, AppServices services, ShellHost host, string outDir, string projectId,
        string boardHost, string prefix)
    {
        string Shot(string name) => Path.Combine(outDir, $"{prefix}-{name}.png");
        var log = new List<string>();
        var good = true;
        var board = shell.Board;
        void Check(string what, bool holds)
        {
            log.Add((holds ? "good: " : "WRONG: ") + what);
            good &= holds;
        }
        async Task<int> End()
        {
            shell.FlushLog();
            log.AddRange(shell.Log.Select(l => "log: " + l.Text));
            if (board.IsConnected)
                await board.DisconnectAsync();
            log.Add(good ? "ok" : "NOT ok");
            File.WriteAllLines(Path.Combine(outDir, prefix + ".txt"), log);
            return good ? 0 : 1;
        }

        var project = services.Projects.Load(projectId) ?? throw new FileNotFoundException("no such project in the capture workspace", projectId);
        shell.OpenProject(project);
        shell.NavigateTo("export");
        await Settle(shell);
        if (shell.CurrentPage is not ExportViewModel export)
        {
            Check("7 내보내기 opens for this project", false);
            return await End();
        }
        string Note() => $"kind={export.BoardNoteKind} text=[{export.BoardNoteText}] link=[{export.BoardNoteLink}] ort commands={export.IsOrtCommands} · " +
                         $"board=[{(board.IsConnected ? board.Name : "none")}] knows=[{(board.Ort is { } o ? $"usable={o.Usable} version={o.Version}" : "nothing")}]";
        OrtBoardNoteKind KindFor(BoardOrtState state) => !state.Usable ? OrtBoardNoteKind.Missing : state.Auto ? OrtBoardNoteKind.Ready : OrtBoardNoteKind.Outdated;

        // 1: as the page opens: the commands for the board folder, nothing about ONNX Runtime
        Save(host, Shot("1-folder"));
        log.Add($"opened: can export={export.CanExport} can pick ort={export.CanPickOrt} [{export.OrtUnavailable}] folder={export.WithBoardFolder} ort={export.WithOrtModel} · " + Note());
        if (!export.CanPickOrt)
        {
            Check("this project has a model for ONNX Runtime (nothing more done)", false);
            return await End();
        }

        // 2: ticking "ONNX Runtime용 모델" turns the card to its commands; under them what any board needs, and the way to 유틸리티
        export.WithOrtModel = true;
        await Settle(shell);
        Save(host, Shot("2-no-board"));
        log.Add("ticked, no board: " + Note());
        Check("ticking the ONNX Runtime way shows its commands", export.IsOrtCommands);
        Check("without a board the line says what any board needs and leads to 유틸리티",
            export.BoardNoteKind == OrtBoardNoteKind.Needs && export.BoardNoteText == OrtExample.BoardNeeds && export.BoardNoteLink == OrtBoardNote.UtilitiesLink);

        // 3: the link without a board: the board page, which asks to connect first
        export.OpenBoardUtilitiesCommand.Execute(null);
        await Settle(shell);
        Save(host, Shot("3-connect-first"));
        if (shell.CurrentPage is not BoardViewModel page)
        {
            Check("the link opens the board page", false);
            return await End();
        }
        log.Add($"link, no board: connected={page.IsConnected} status tab={page.IsStatusTab} utilities tab={page.IsUtilitiesTab}");

        // 4: … and 유틸리티 right after the connection
        page.Host = boardHost;
        await page.ConnectCommand.ExecuteAsync(null);
        log.Add($"connect: connected={page.IsConnected} error=[{page.ConnectError}] runner={board.Agent?.RunnerVersion} name=[{board.Name}]");
        if (!page.IsConnected)
        {
            Check("the board answers (nothing more done)", false);
            return await End();
        }
        await page.Utilities.Ready;
        await Settle(shell);
        Save(host, Shot("4-utilities"));
        var card = page.Utilities.Ort;
        log.Add($"connected: status tab={page.IsStatusTab} utilities tab={page.IsUtilitiesTab} card={card.State} chip=[{card.ChipText}] title=[{card.Title}] · " + Note());
        Check("유틸리티 shows right after the connection the link asked for", page.IsUtilitiesTab && !page.IsStatusTab);
        var real = board.Ort;
        Check("the connection keeps what the card read", real is not null && real.Usable == (card.State == UtilityCardState.Installed));
        if (real is null)
            return await End();

        // 5: back on 7 내보내기 (from the tab most people are on): what this board has
        page.IsStatusTab = true;
        shell.NavigateTo("export");
        await WaitUntil(() => export.BoardNoteKind != OrtBoardNoteKind.Needs, TimeSpan.FromSeconds(20));
        await Settle(shell);
        Save(host, Shot("5-board"));
        log.Add("with the board: " + Note());
        Check("the page is the one that was open before", ReferenceEquals(shell.CurrentPage, export));
        Check("the line says what the connected board has, by its name",
            export.BoardNoteKind == KindFor(real) && export.BoardNoteText.Contains($"({board.Name})") && export.HasBoardNoteLink == (KindFor(real) != OrtBoardNoteKind.Ready));

        // 6: a board without ONNX Runtime, made up here (the board itself is not touched): the sentence of the mockup and the link
        board.SetOrt(new BoardOrtState());
        await Settle(shell);
        Save(host, Shot("6-missing"));
        log.Add("a board without it (made up): " + Note());
        Check("a board without ONNX Runtime gets the sentence of the mockup and the link",
            export.BoardNoteKind == OrtBoardNoteKind.Missing && export.BoardNoteText == $"연결된 보드({board.Name})에 ONNX Runtime이 없어요." && export.HasBoardNoteLink);
        // the column of that card: where the two cards are taller than the page (the smallest window) it scrolls, so the
        // last button can be reached
        if (FindWhere<System.Windows.Controls.ScrollViewer>(host, s => s.Name == "Side") is { } side)
        {
            log.Add($"right column: cards {side.ExtentHeight:0} px in {side.ViewportHeight:0} px, it scrolls {side.ScrollableHeight:0} px");
            if (side.ScrollableHeight > 0)
            {
                side.ScrollToEnd();
                await Settle(shell);
                Save(host, Shot("6b-missing-end"));
                log.Add($"right column at its end: {side.VerticalOffset:0} of {side.ScrollableHeight:0} px");
                side.ScrollToHome();
                await Settle(shell);
            }
        }
        else
            Check("the right column of 7 내보내기 is there", false);

        // 7: the link with a board: 유틸리티, which reads the board (so what is true comes back)
        export.OpenBoardUtilitiesCommand.Execute(null);
        await page.Utilities.Ready;
        await Settle(shell);
        Save(host, Shot("7-utilities-again"));
        log.Add($"link, with the board: page={shell.CurrentPage?.GetType().Name} utilities tab={page.IsUtilitiesTab} card={card.State} · " + Note());
        Check("the link opens 유틸리티 of the connected board", ReferenceEquals(shell.CurrentPage, page) && page.IsUtilitiesTab);
        Check("유틸리티 read the board and the connection follows", board.Ort is { } read && read.Usable == real.Usable && read.Version == real.Version);

        // 8: the link once more, 유틸리티 showing already: it is read again (once), and the line on the way back is the true one
        shell.NavigateTo("export");
        await Settle(shell);
        log.Add("back: " + Note());
        Check("the line follows what 유틸리티 read", export.BoardNoteKind == KindFor(real));
        board.SetOrt(new BoardOrtState());
        export.OpenBoardUtilitiesCommand.Execute(null);
        await page.Utilities.Ready;
        await Settle(shell);
        Check("the link with 유틸리티 showing already reads the board again", page.IsUtilitiesTab && board.Ort is { } reread && reread.Usable == real.Usable);
        shell.NavigateTo("export");
        await Settle(shell);
        log.Add("back again: " + Note());
        Check("… and the line is the true one again", export.BoardNoteKind == KindFor(real));

        // 9: the connection ends while the page shows: nothing is known of a board any more
        await board.DisconnectAsync();
        await Settle(shell);
        Save(host, Shot("8-disconnected"));
        log.Add("disconnected: " + Note());
        Check("without the connection the line is the one for any board again", export.BoardNoteKind == OrtBoardNoteKind.Needs && export.HasBoardNoteLink);

        // 10: a connection nobody asked yet (the board page did not make it): the page asks the board itself
        shell.NavigateTo("home");
        try
        {
            await board.ConnectAsync(new BoardTarget(boardHost, page.User.Trim() is { Length: > 0 } user ? user : "root"));
        }
        catch (BoardException e)
        {
            log.Add("second connection: " + e.Message);
        }
        Check("connected again, and nobody asked this connection yet", board.IsConnected && board.Ort is null);
        shell.NavigateTo("export");
        await WaitUntil(() => export.BoardNoteKind != OrtBoardNoteKind.Needs, TimeSpan.FromSeconds(20));
        await Settle(shell);
        Save(host, Shot("9-asked"));
        log.Add("the page asked: " + Note());
        Check("the page asked the board and says what it has", board.Ort is not null && export.BoardNoteKind == KindFor(real));

        // 11: the commands for the board folder say nothing of ONNX Runtime; without that way ticked they are the only ones
        export.IsOrtCommands = false;
        await Settle(shell);
        Save(host, Shot("10-folder-commands"));
        export.WithOrtModel = false;
        Check("without the ONNX Runtime way the card shows the board folder's commands", !export.IsOrtCommands);
        export.WithOrtModel = true;
        Check("… and ticking it again shows its commands with the board's line", export.IsOrtCommands && export.BoardNoteKind == KindFor(real));
        return await End();
    }

    /// <summary>
    /// <c>--project &lt;id&gt; --board &lt;address&gt; --board-ort [--board-video &lt;file&gt;]</c>: 보드 › 실행 with 실행 방법
    /// "ONNX Runtime" on the real board (docs/mockups/mockup-onnxruntime.html ⑥ ⑦). The run tab once the board said what
    /// it has, the ONNX Runtime card of 유틸리티 with [실행 탭에서 돌려 보기] and the tab that button opens, the project's
    /// check pictures and the toolkit's sample pictures (ONNX Runtime, then the app's runner for the comparison), saved
    /// results, the other way and back on the second NPU, a video, models of other projects that are on the board with
    /// and without their ONNX Runtime form, and the graphs of 상태. Nothing is installed: on a board without the app's
    /// ONNX Runtime the capture says so and ends. Uses the board's NPU (allowed for the app's own programs) and puts the
    /// project's model on the board. Writes <c>&lt;prefix&gt;.txt</c>.
    /// With <c>--board-stop ort|compare</c> the capture does one thing instead: it presses [멈추기] in the middle of the
    /// pictures (while ONNX Runtime runs them, or while the app's runner runs them for the comparison) and ends well when
    /// the run ended, the board keeps no program and no busy file of it, and the next picture runs.
    /// </summary>
    private static async Task<int> BoardOrtAsync(ShellViewModel shell, AppServices services, ShellHost host, string outDir, string projectId,
        string boardHost, string? video, string prefix, string? stop = null)
    {
        string Shot(string name) => Path.Combine(outDir, $"{prefix}-{name}.png");
        var log = new List<string>();
        var project = services.Projects.Load(projectId) ?? throw new FileNotFoundException("no such project in the capture workspace", projectId);
        shell.OpenProject(project);
        shell.NavigateTo("board");
        var page = (BoardViewModel)shell.CurrentPage!;
        page.Host = boardHost;
        await page.ConnectCommand.ExecuteAsync(null);
        log.Add($"connect: connected={page.IsConnected} error=[{page.ConnectError}] runner={shell.Board.Agent?.RunnerVersion}");
        var run = page.Run;

        async Task<int> End(bool good)
        {
            shell.FlushLog();
            log.AddRange(shell.Log.Select(l => "log: " + l.Text));
            if (shell.Board.IsConnected)
                await shell.Board.DisconnectAsync();
            log.Add(good ? "ok" : "NOT ok");
            File.WriteAllLines(Path.Combine(outDir, prefix + ".txt"), log);
            return good ? 0 : 1;
        }

        string Way() => $"row={run.CanChooseWay} ort={run.IsWayOrt} basic={run.IsWayBasic} npu={run.Npu} help=[{run.WayHelp}] error=[{run.Error}] " +
                        $"target=[{run.TargetTitle} · {run.TargetCaption} · {run.SizeNote}]";
        string Compare() => $"{run.CompareTitle}=[{(run.HasCompare ? run.CompareChip : "없음")}] tip=[{run.CompareTip}] " +
                            $"{run.CompareHead}/{run.CompareOtherHead}=[{string.Join(" | ", run.CompareRows.Select(r => $"{r.Name} {r.Board} {r.Pc}"))}]";
        string Result() => $"hud=[{run.HudWay} · {run.HudTime}] tag=[{run.PictureTag}] average=[{(run.HasAverage ? run.AverageText : "없음")}] basic=[{run.BasicTimeText}] " +
                           $"tip=[{run.BasicTimeTip}] parts=[{(run.HasParts ? run.NpuPartText + " | " + run.CpuPartText : "")}] pc=[{run.PcEstimateText}] " +
                           $"checks=[{string.Join(" | ", run.Checks.Select(c => $"{c.Text} ({c.Detail})"))}] " +
                           $"badges=[{string.Join(" ", run.Photos.Select(p => p.Name + ":" + p.Badge))}] boxes=[{string.Join(" | ", run.Boxes.Select(b => b.Label))}] " +
                           $"{Compare()} task=[{shell.TaskTitle} · {shell.TaskDetail}]";
        bool AllRan() => run.Error.Length == 0 && run.Photos.Count > 0 && run.Photos.All(p => p.State == PhotoState.Done);

        if (!page.IsConnected)
            return await End(false);

        // 실행: the row "실행 방법" comes once the board said what it has of ONNX Runtime
        page.IsRunTab = true;
        await Settle(shell);
        log.Add("run tab: " + Way());
        await WaitUntil(() => run.CanChooseWay, TimeSpan.FromSeconds(20));
        await Settle(shell);
        Save(host, Shot("1-run-basic"));
        log.Add("run tab, board asked: " + Way());
        if (!run.CanChooseWay)
        {
            log.Add("nothing more done: the board has no ONNX Runtime of this app, or this model has no form for it (보드 › 유틸리티 puts it there).");
            return await End(false);
        }

        // a model that runs only with ONNX Runtime (design §11, docs/mockups/mockup-run-way.html ⑥): 기본 is off and says
        // why, 속도 재기 and 오래 돌려 보기 of 관리 are off and say why (looked at before anything is on the board), and a
        // few pictures run with ONNX Runtime alone (the runner cannot run the model, so nothing is compared)
        if (project.Model is { } splitModel && RunWays.IsSplit(splitModel))
        {
            log.Add($"split: basic enabled={run.CanWayBasic} tip=[{run.BasicWayTip}]");
            var splitGood = run.IsWayOrt && !run.CanWayBasic;
            page.IsManageTab = true;
            await page.Manage.Ready;
            await Settle(shell);
            Save(host, Shot("2-split-manage"));
            log.Add($"manage: bench={page.Manage.BenchCommand.CanExecute(null)} soak={page.Manage.StartSoakCommand.CanExecute(null)} " +
                    $"help=[{page.Manage.BenchHelp} | {page.Manage.SoakHelp}] error=[{page.Manage.Error}] " +
                    $"board models=[{string.Join(" | ", page.Manage.Models.Select(m => $"{m.Title} · {m.Caption}"))}]");
            splitGood &= !page.Manage.BenchCommand.CanExecute(null) && !page.Manage.StartSoakCommand.CanExecute(null);
            page.IsRunTab = true;
            await Settle(shell);
            log.Add("run tab again: " + Way());
            var splitPictures = services.Data.TestImages(project).Take(4).ToList();
            if (splitPictures.Count == 0)
                splitPictures.Add(services.EngineLayout!.SampleImage);
            var splitStarted = DateTime.Now;
            await run.RunPhotosAsync(splitPictures);
            await run.Ready;
            await Settle(shell);
            Save(host, Shot("4-split-photos"));
            log.Add($"pictures ({(DateTime.Now - splitStarted).TotalSeconds:0.0} s): " + Way());
            log.Add("pictures: " + Result());
            splitGood &= AllRan() && !run.HasCompare;
            foreach (var photo in run.Photos.Skip(1))
            {
                run.SelectPhotoCommand.Execute(photo);
                await run.Ready;
                await Settle(shell);
                log.Add($"picture {photo.Name}: hud=[{run.HudTime}] boxes={run.Boxes.Count}");
            }

            // a video the same way (--board-video): a model that gives boxes by itself (yolo26n, 2026-12-09) has them drawn
            // on the frames and in the saved mp4 and CSV
            if (video is not null)
            {
                var videoDir = Directory.CreateDirectory(Path.Combine(outDir, prefix + "-saved")).FullName;
                if (services.Dialogs is SilentDialogs quiet)
                    quiet.Folder = videoDir;
                run.IsVideoMode = true;
                await run.OpenVideoAsync(video);
                await run.RunVideoCommand.ExecuteAsync(null);
                await Settle(shell);
                Save(host, Shot("4b-split-video"));
                log.Add($"video: error=[{run.Error}] {run.ProgressText} frames={run.FrameMax + 1} speed=[{run.SpeedText}] {run.VideoTimeLabel}=[{run.NpuAverageText}] " +
                        $"caption=[{run.VideoCaption}] hud=[{run.HudFrame} {run.HudVideoTime} {run.HudCount}] boxes=[{string.Join(" | ", run.VideoBoxes.Select(b => b.Label))}]");
                splitGood &= run.Error.Length == 0 && run.FrameMax > 0 && run.VideoBoxes.Count > 0;
                await run.SaveVideoResultCommand.ExecuteAsync(null);
                log.Add($"saved video: [{run.VideoSaveText}] error=[{run.Error}] files=[{string.Join(" ", Directory.GetFiles(videoDir).Select(f => Path.GetFileName(f)).Order())}]");
                run.IsPhotoMode = true;
                await Settle(shell);
            }

            // 관리 after the run: the model is on the board without net.so and is listed with its way (ONNX Runtime only),
            // it runs as a model of the board (as one of another project would), 속도 재기 is off for it, and [지우기]
            // takes it off the board again (the capture's dialogs say yes)
            page.IsManageTab = true;
            await page.Manage.Ready;
            await Settle(shell);
            string Rows() => string.Join(" | ", page.Manage.Models.Select(m => $"{m.Title} · {m.Caption} · 기본={m.HasBasic} · ONNX Runtime={m.HasOrt}"));
            log.Add("board models after the run: [" + Rows() + "]");
            Save(host, Shot("5-split-listed"));
            var listed = page.Manage.Models.FirstOrDefault(m => m.Info.Manifest?.Project == project.Id);
            splitGood &= listed is { IsApp: true, HasBasic: false, HasOrt: true };
            if (listed is not null)
            {
                run.UseBoardModel(listed.Info);
                page.IsRunTab = true;
                await Settle(shell);
                log.Add("as a model of the board: " + Way());
                splitGood &= run.IsBoardModel && run.IsWayOrt && !run.CanWayBasic;
                await run.RunPhotosAsync([splitPictures[0]]);
                await run.Ready;
                await Settle(shell);
                Save(host, Shot("6-split-board-model"));
                log.Add("as a model of the board: " + Result());
                splitGood &= AllRan() && !run.HasCompare;
                page.IsManageTab = true;
                await page.Manage.Ready;
                await Settle(shell);
                log.Add($"manage for it: bench={page.Manage.BenchCommand.CanExecute(null)} soak={page.Manage.StartSoakCommand.CanExecute(null)} " +
                        $"help=[{page.Manage.BenchHelp}]");
                splitGood &= !page.Manage.BenchCommand.CanExecute(null) && !page.Manage.StartSoakCommand.CanExecute(null);
                await page.Manage.DeleteModelCommand.ExecuteAsync(listed);
                await Settle(shell);
                log.Add("after [지우기]: [" + Rows() + $"] error=[{page.Manage.Error}]");
                splitGood &= page.Manage.Error.Length == 0 && page.Manage.Models.All(m => m.Info.Manifest?.Project != project.Id);
                // the folder it ran is gone: the run tab is back on the project's model, which is not on the board any more
                log.Add("run tab after [지우기]: " + Way());
                splitGood &= !run.IsBoardModel && run.TargetCaption == "실행하면 보드에 올려요" && run.IsWayOrt && !run.CanWayBasic;
            }
            return await End(splitGood);
        }

        // ⑥ the card of 유틸리티 and its button
        page.IsUtilitiesTab = true;
        var card = page.Utilities.Ort;
        await page.Utilities.Ready;
        await Settle(shell);
        if (!card.IsOpen)
            card.IsOpen = true;
        await Settle(shell);
        Save(host, Shot("2-card"));
        log.Add($"card: state={card.State} chip=[{card.ChipText}] title=[{card.Title}] meta=[{card.Meta}] open={card.IsOpen} button={card.TryInRunTabCommand.CanExecute(null)}");
        card.TryInRunTabCommand.Execute(null);
        await Settle(shell);
        Save(host, Shot("3-run-ort-empty"));
        log.Add($"button: run tab={page.IsRunTab} " + Way());
        var good = page.IsRunTab && run.IsWayOrt;

        // ⑦ pictures: ONNX Runtime first, then the app's runner runs the same ones for "기본 실행과 비교"
        var pictures = services.Data.TestImages(project).ToList();
        if (services.EngineLayout is { } layout && Directory.Exists(layout.DefaultCalibrationDir))
            pictures.AddRange(Directory.GetFiles(layout.DefaultCalibrationDir).Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".png", StringComparison.OrdinalIgnoreCase)).Order().Take(Math.Max(0, 6 - pictures.Count)));
        if (stop is not null)
        {
            var from = DateTime.Now;
            var going = run.RunPhotosAsync(pictures);
            await WaitUntil(() => going.IsCompleted || (stop == "compare" ? run.Photos.Any(p => p.Basic is not null) : run.Photos.Any(p => p.State == PhotoState.Done)),
                TimeSpan.FromMinutes(3));
            var pressed = DateTime.Now;
            var early = going.IsCompleted;
            run.StopCommand.Execute(null);
            await going;
            await run.Ready;
            await Settle(shell);
            Save(host, Shot("4-stopped"));
            log.Add($"stop ({stop}): pressed after {(pressed - from).TotalSeconds:0.0} s{(early ? " (the run had ended)" : "")}, the run ended " +
                    $"{(DateTime.Now - pressed).TotalSeconds:0.0} s later: " + Result());
            // what the board keeps of it: right away, and a moment later (the program ends when its connection closes)
            const string look = "(ps -ef 2>/dev/null || ps w) | grep -E 'ort_serve|topst-runner serve' | grep -v grep; echo ==; ls -A /tmp/topst-runner 2>/dev/null; echo ==; ls -A /tmp/topst-ort 2>/dev/null";
            string Flat(string text) => string.Join(" | ", text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0));
            var now = await shell.Board.Ssh!.RunAsync(look);
            log.Add("board right after the stop: [" + Flat(now.StdOut) + "]");
            await Task.Delay(TimeSpan.FromSeconds(6));
            var later = await shell.Board.Ssh!.RunAsync(look);
            log.Add("board 6 s later: [" + Flat(later.StdOut) + "]");
            var parts = later.StdOut.Split("==");
            good &= !early && run.Error.Length == 0 && parts.Length == 3 && parts[0].Trim().Length == 0 && parts[1].Trim().Length == 0;
            // and the board is free for the next picture
            await run.RunPhotosAsync([pictures[0]]);
            await run.Ready;
            await Settle(shell);
            Save(host, Shot("5-after-stop"));
            log.Add("next picture: " + Result());
            good &= run.Error.Length == 0 && run.Photos[^1].State == PhotoState.Done;
            return await End(good);
        }
        var started = DateTime.Now;
        var running = run.RunPhotosAsync(pictures);
        await WaitUntil(() => running.IsCompleted || run.Photos.Any(p => p.State == PhotoState.Done), TimeSpan.FromMinutes(3));
        await Settle(shell);
        Save(host, Shot("4-ort-running"));
        log.Add($"first picture after {(DateTime.Now - started).TotalSeconds:0.0} s: " + Result());
        await WaitUntil(() => running.IsCompleted || run.Photos.Any(p => p.Basic is not null), TimeSpan.FromMinutes(3));
        await Settle(shell);
        Save(host, Shot("4b-ort-comparing"));
        log.Add($"comparison pass after {(DateTime.Now - started).TotalSeconds:0.0} s: " + Result());
        await running;
        await run.Ready;
        await Settle(shell);
        Save(host, Shot("5-ort-photos"));
        log.Add($"pictures ({(DateTime.Now - started).TotalSeconds:0.0} s): " + Way());
        log.Add("pictures: " + Result());
        good &= AllRan() && run.HasAverage && run.Photos.All(p => p.Basic is not null);
        foreach (var photo in run.Photos.Skip(1))
        {
            run.SelectPhotoCommand.Execute(photo);
            await run.Ready;
            await Settle(shell);
            log.Add($"picture {photo.Name}: hud=[{run.HudTime}] boxes={run.Boxes.Count} {Compare()}");
        }
        Save(host, Shot("5b-ort-photo-other"));

        // "결과 저장" into a folder next to the shots, as if the user picked it
        var saveDir = Directory.CreateDirectory(Path.Combine(outDir, prefix + "-saved")).FullName;
        if (services.Dialogs is SilentDialogs silent)
            silent.Folder = saveDir;
        string Saved() => string.Join(" ", Directory.GetFiles(saveDir).Select(f => Path.GetFileName(f)).Order());
        await run.SavePhotosCommand.ExecuteAsync(null);
        await Settle(shell);
        Save(host, Shot("5c-ort-saved"));
        log.Add($"saved pictures: [{run.PhotoSaveText}] files=[{Saved()}]");

        // the other way: the same pictures run again with the app's runner, and the screen is the one from before
        run.IsWayBasic = true;
        await run.WayRun;
        await run.Ready;
        await Settle(shell);
        Save(host, Shot("6-basic-again"));
        log.Add("기본: " + Way());
        log.Add("기본: " + Result());
        good &= AllRan() && !run.IsWayOrt;
        await run.SavePhotosCommand.ExecuteAsync(null);
        log.Add($"saved pictures (기본): [{run.PhotoSaveText}] files=[{Saved()}]");

        // and back, on the second NPU
        run.IsNpu1 = true;
        run.IsWayOrt = true;
        await run.WayRun;
        await run.Ready;
        await Settle(shell);
        Save(host, Shot("7-ort-npu1"));
        log.Add("NPU 1: " + Way());
        log.Add("NPU 1: " + Result());
        good &= AllRan() && run.IsWayOrt;

        var history = shell.Board.History;
        string Busiest(int npu, DateTimeOffset since) =>
            history.Samples.Where(s => s.At >= since).Select(s => s.Status.Npus.Length > npu ? s.Status.Npus[npu].Busy : 0).DefaultIfEmpty(0).Max()
                .ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        if (video is not null)
        {
            // a video the same way, still on the second NPU: only ONNX Runtime runs it
            var from = DateTimeOffset.Now;
            run.IsVideoMode = true;
            await run.OpenVideoAsync(video);
            await Settle(shell);
            Save(host, Shot("8-video-ready"));
            var playing = run.RunVideoCommand.ExecuteAsync(null);
            await WaitUntil(() => playing.IsCompleted || (run.TotalFrames > 0 && run.DoneFrames >= run.TotalFrames / 2), TimeSpan.FromMinutes(5));
            await Settle(shell);
            Save(host, Shot("8b-video-running"));
            log.Add($"video mid: {run.ProgressText} speed=[{run.SpeedText}] {run.VideoTimeLabel}=[{run.NpuAverageText}] remain=[{run.RemainText}] " +
                    $"hud=[{run.HudFrame} {run.HudVideoTime} {run.HudCount}] status=[NPU {page.Npu0Now} / {page.Npu1Now} · CPU {page.CpuNow}] task=[{shell.TaskTitle} · {shell.TaskDetail}]");
            await playing;
            await Settle(shell);
            Save(host, Shot("8c-video-done"));
            log.Add($"video done: error=[{run.Error}] {run.ProgressText} frames={run.FrameMax + 1} speed=[{run.SpeedText}] {run.VideoTimeLabel}=[{run.NpuAverageText}] " +
                    $"caption=[{run.VideoCaption}] help=[{run.WayHelp}] busiest NPU 0=[{Busiest(0, from)}] NPU 1=[{Busiest(1, from)}]");
            good &= run.Error.Length == 0 && run.FrameMax > 0;
            await run.SaveVideoResultCommand.ExecuteAsync(null);
            log.Add($"saved video: [{run.VideoSaveText}] error=[{run.Error}] files=[{Saved()}]");
            run.IsPhotoMode = true;
        }
        run.IsNpu0 = true;

        // models of other projects that are on the board: one with its ONNX Runtime form keeps the row, one without loses it
        page.IsManageTab = true;
        await page.Manage.Ready;
        await Settle(shell);
        log.Add($"board models: [{string.Join(" | ", page.Manage.Models.Select(m => $"{m.Title} · {m.Caption} · app={m.IsApp} · form={m.Info.Manifest?.Ort?.File ?? "없음"}"))}]");
        if (page.Manage.Models.FirstOrDefault(m => m.IsApp && m.Info.Manifest is { Ort: not null } manifest && manifest.Project != project.Id) is { } withForm)
        {
            page.Manage.RunModelCommand.Execute(withForm);
            await Settle(shell);
            log.Add("board model with the form: " + Way());
            good &= run.CanChooseWay && run.IsWayOrt;
            await run.RunPhotosAsync([services.EngineLayout!.SampleImage]);
            await run.Ready;
            await Settle(shell);
            Save(host, Shot("9-board-model-ort"));
            log.Add("board model with the form: " + Result());
            good &= AllRan();
        }
        if (page.Manage.Models.FirstOrDefault(m => m.Info.Manifest?.Ort is null) is { } withoutForm)
        {
            page.Manage.RunModelCommand.Execute(withoutForm);
            await Settle(shell);
            Save(host, Shot("9b-board-model-no-form"));
            log.Add("board model without the form: " + Way());
            good &= !run.CanChooseWay && run.IsWayBasic;
        }
        run.UseProjectModelCommand.Execute(null);
        await Settle(shell);
        log.Add("project model again: " + Way());

        // the graphs of 상태 after all of the above: the runs with their names, and which NPU was busy
        page.IsStatusTab = true;
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        await Settle(shell);
        Save(host, Shot("10-status-graphs"));
        log.Add($"graphs: samples={history.Samples.Count} runs=[{string.Join(" | ", history.Spans.Select(s => $"{s.Label} {((s.To ?? DateTimeOffset.Now) - s.From).TotalSeconds:0} s"))}] " +
                $"busiest NPU 0=[{Busiest(0, DateTimeOffset.MinValue)}] NPU 1=[{Busiest(1, DateTimeOffset.MinValue)}]");
        return await End(good);
    }

    private static async Task WaitUntil(Func<bool> done, TimeSpan limit)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!done() && watch.Elapsed < limit)
            await Task.Delay(100);
    }

    /// <summary>
    /// Turns the mouse wheel over the code box of the open card and says whether the page around it moved. The box has a
    /// scroller of its own (lines longer than a narrow window move sideways), and a scroller keeps the wheel for itself
    /// unless it is told to pass it on (<see cref="WheelPass"/>): without that the page stands still under the pointer.
    /// The two events are raised as the input system raises them: the preview first, then the wheel event, already
    /// marked handled when the preview was.
    /// </summary>
    private static string WheelOverCodeBox(FrameworkElement root)
    {
        root.UpdateLayout();
        // drawn without a window nothing "is visible": what is shown has a size
        if (FindWhere<System.Windows.Controls.ScrollViewer>(root, s => WheelPass.GetToParent(s) && s.ActualWidth > 0) is not { } box)
            return "no code box found";
        System.Windows.Controls.ScrollViewer? page = null;
        for (var parent = VisualTreeHelper.GetParent(box); parent is not null && page is null; parent = VisualTreeHelper.GetParent(parent))
            page = parent as System.Windows.Controls.ScrollViewer;
        if (page is null)
            return "no page around the code box";
        var before = page.VerticalOffset;
        var over = box.Content as UIElement ?? box;
        var mouse = System.Windows.Input.Mouse.PrimaryDevice;

        // one notch down over the code; where the page is afterwards (and back again)
        double Turn()
        {
            var preview = new System.Windows.Input.MouseWheelEventArgs(mouse, Environment.TickCount, -120) { RoutedEvent = UIElement.PreviewMouseWheelEvent };
            over.RaiseEvent(preview);
            over.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(mouse, Environment.TickCount, -120) { RoutedEvent = UIElement.MouseWheelEvent, Handled = preview.Handled });
            page.UpdateLayout();
            var now = page.VerticalOffset;
            page.ScrollToVerticalOffset(before);
            page.UpdateLayout();
            return now;
        }

        var after = Turn();
        // the same turn with the pass switched off: the box keeps the wheel, which is what this check is there to catch
        WheelPass.SetToParent(box, false);
        var kept = Turn();
        WheelPass.SetToParent(box, true);
        var reach = $"it can go to {page.ScrollableHeight:0}, the box sideways to {box.ScrollableWidth:0}; without the pass {before:0} -> {kept:0}";
        return after > before ? $"page moved {before:0} -> {after:0} ({reach})" : $"page did not move from {before:0} ({reach})";
    }

    private static T? FindWhere<T>(DependencyObject root, Func<T, bool> wanted) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found && wanted(found))
                return found;
            if (FindWhere(child, wanted) is { } deeper)
                return deeper;
        }
        return null;
    }

    private static T? Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found)
                return found;
            if (Find<T>(child) is { } deeper)
                return deeper;
        }
        return null;
    }

    /// <summary>Waits for what a page loads in the background (thumbnails, results) and for queued UI work.</summary>
    /// <summary>
    /// <c>--board-utilities demo</c>: every state of 보드 › 유틸리티 (docs/mockups/mockup-board-python.html) with made-up
    /// board answers, no board and no network.
    /// </summary>
    private static async Task<int> BoardUtilitiesDemoAsync(ShellViewModel shell, ShellHost host, string outDir, string prefix)
    {
        string Shot(string name) => Path.Combine(outDir, $"{prefix}-{name}.png");
        shell.NavigateTo("board");
        await Settle(shell);
        var page = (BoardViewModel)shell.CurrentPage!;
        page.IsConnected = true;
        page.ChipText = "연결됨";
        page.ChipKind = ChipKind.Ok;
        page.HeaderCaption = "ai-g-topst · 192.168.0.100";
        page.IsUtilitiesTab = true;
        var u = page.Utilities;
        const long Gb = 1L << 30, Mb = 1L << 20;
        var stock = new BoardUtilityState { FreeBytes = (long)(3.2 * Gb), TempFreeBytes = 684 * Mb };
        var withPython = stock with { BoardCommands = new Dictionary<string, string> { ["python3"] = "Python 3.10.13" } };
        var installed = stock with
        {
            Installed = true, Version = "3.12.16", InstalledAt = DateTimeOffset.Now.Date.AddHours(23).AddMinutes(41), Bytes = 87 * Mb,
            Commands = ["python3.12", "python3"], FreeBytes = (long)(3.1 * Gb),
        };
        var installedBeside = installed with { Commands = ["python3.12"], BoardCommands = withPython.BoardCommands };
        // ONNX Runtime · NPU 실행 공급자 (docs/mockups/mockup-onnxruntime.html ③–⑥): what a board says of it
        var o = u.Ort;
        var ortStock = new BoardOrtState { FreeBytes = stock.FreeBytes };
        var ortReady = new BoardOrtState { HasPython = true, FreeBytes = installed.FreeBytes };
        var ortInstalled = ortReady with
        {
            Installed = true, Linked = true, Auto = true, Version = "1.32.0", Numpy = "2.5.5", Provider = o.Package?.Version ?? "0.4.0", Npus = [0, 1],
            InstalledAt = DateTimeOffset.Now.Date.AddHours(23).AddMinutes(52), Bytes = o.Spec?.InstalledBytes ?? 0, FreeBytes = (long)(3.0 * Gb),
        };
        // installed by an app before provider 0.4.0: programs there would need a line of their own for the provider
        var ortOld = ortInstalled with { Auto = false, Provider = "0.3.0" };
        o.ShowForCapture(UtilityCardState.NotInstalled, ortStock);

        u.ShowForCapture(UtilityCardState.NotInstalled, stock);
        await Settle(shell);
        Save(host, Shot("1-list"));
        u.ShowForCapture(UtilityCardState.NotInstalled, withPython);
        await Settle(shell);
        Save(host, Shot("1b-list-board-has-python"));
        u.ShowForCapture(UtilityCardState.Confirm, stock);
        await Settle(shell);
        Save(host, Shot("2-confirm"));
        u.ShowForCapture(UtilityCardState.Confirm, withPython, downloaded: true);
        await Settle(shell);
        Save(host, Shot("2b-confirm-downloaded-board-has-python"));
        u.ShowForCapture(UtilityCardState.Installing, stock, elapsed: TimeSpan.FromSeconds(9));
        await Settle(shell);
        Save(host, Shot("3-installing"));
        u.ShowForCapture(UtilityCardState.Installed, installed);
        await Settle(shell);
        Save(host, Shot("4-installed"));
        u.ShowForCapture(UtilityCardState.Installed, installedBeside);
        await Settle(shell);
        Save(host, Shot("4b-installed-beside-board-python"));
        u.ShowForCapture(UtilityCardState.Failed, stock, error: "파이썬을 받지 못했어요.", help: "인터넷 연결을 확인하고 다시 시도해 주세요. 받던 부분부터 이어서 받아요.");
        await Settle(shell);
        Save(host, Shot("5-failed"));

        // ONNX Runtime on a board that has the app's Python (③ ④ ⑤ ⑥), then on one that has none (it comes along)
        async Task Ort(string name, UtilityCardState state, BoardOrtState board, bool downloaded = false, string error = "", string help = "",
            double upload = 0.58, int seconds = 0, bool open = false)
        {
            o.ShowForCapture(state, board, downloaded, error, help, upload, seconds > 0 ? TimeSpan.FromSeconds(seconds) : null, open);
            await Settle(shell);
            Save(host, Shot(name));
        }
        u.ShowForCapture(UtilityCardState.Installed, installed);
        await Ort("6-ort-list", UtilityCardState.NotInstalled, ortReady);
        await Ort("7-ort-confirm", UtilityCardState.Confirm, ortReady);
        await Ort("7b-ort-confirm-downloaded", UtilityCardState.Confirm, ortReady, downloaded: true);
        await Ort("8-ort-installing", UtilityCardState.Installing, ortReady, seconds: 11);
        await Ort("9-ort-installed", UtilityCardState.Installed, ortInstalled, open: true);
        var wheel = WheelOverCodeBox(host);
        await Ort("9b-ort-installed-closed", UtilityCardState.Installed, ortInstalled);
        await Ort("9c-ort-old", UtilityCardState.Installed, ortOld, open: true);
        var oldChip = $"old install: chip=[{o.ChipText}] {o.ChipKind} update={o.NeedsUpdate} can={o.InstallCommand.CanExecute(null)} note=[{o.HeaderNote}]";
        await Ort("9d-ort-old-confirm", UtilityCardState.Confirm, ortOld);
        var oldConfirm = $"old install, confirm: button=[{o.StartInstallText}] title=[{o.Title}] chip=[{o.ChipText}] {o.ChipKind} put=[{o.PutText}] text=[{o.Description}]";
        await Ort("9e-ort-old-updating", UtilityCardState.Installing, ortOld, seconds: 11);
        var oldUpdating = $"old install, updating: title=[{o.Title}] chip=[{o.ChipText}] put=[{o.PutText}]";
        await Ort("9f-ort-old-failed", UtilityCardState.Failed, ortOld, error: "앱의 파이썬에 연결하지 못했어요",
            help: "같은 이름(telechips_ndolphin_ep)의 파이썬 패키지를 라이브러리로 넣었다면 지우고 다시 시도해 주세요.", upload: 1, seconds: 23);
        var oldFailed = $"old install, update failed: title=[{o.Title}] chip=[{o.ChipText}] put=[{o.PutText}] note=[{o.HeaderNote}]";
        await Ort("10-ort-failed", UtilityCardState.Failed, ortReady, error: "ONNX Runtime이 NPU 실행 공급자를 불러오지 못했어요",
            help: "보드를 껐다 켠 뒤 다시 시도해 주세요. 그래도 안 되면 아래 기록을 TOPST에 보내 주세요.", upload: 1, seconds: 19);
        u.ShowForCapture(UtilityCardState.NotInstalled, stock);
        await Ort("11-ort-list-no-python", UtilityCardState.NotInstalled, ortStock);
        await Ort("12-ort-confirm-no-python", UtilityCardState.Confirm, ortStock);
        await Ort("13-ort-installing-no-python", UtilityCardState.Installing, ortStock, upload: 0.31, seconds: 34);
        File.WriteAllLines(Path.Combine(outDir, prefix + ".txt"),
            [$"catalog: {u.Catalog?.Root} python={u.Python?.Version} {u.Python?.Download.Bytes} B", $"problem=[{u.Problem}]",
             $"onnxruntime: {o.Spec?.Version} {o.Spec?.DownloadBytes} B package=[{o.PackageText}] problem=[{o.Problem}]",
             $"snippet=[{o.Snippet}]", $"help=[{o.SnippetHelp}]", oldChip, oldConfirm, oldUpdating, oldFailed, $"wheel over the code box: {wheel}"]);
        return u.Python is null || o.Spec is null || !wheel.StartsWith("page moved", StringComparison.Ordinal) ? 1 : 0;
    }

    /// <summary>
    /// <c>--board-utilities &lt;address&gt; [--remove] [--install]</c>: 보드 › 유틸리티 with the real board — what it has;
    /// with <c>--remove</c> it takes an installed Python off first ([지우기]), with <c>--install</c> it installs it for real
    /// ([설치] → [설치 시작]: downloads the file once into the capture's workspace, then puts it on the board).
    /// <c>--remove-ort</c> and <c>--install-ort</c> do the same with ONNX Runtime and the NPU execution provider, which
    /// brings the app's Python along where the board has none. They need <c>--expect-root &lt;folder&gt;</c>, the app's
    /// folder on the board as this app's catalog has it (<c>/opt/topst-toolkit</c>): a capture started from an app folder
    /// with another catalog changes nothing. And they send only files this PC already has (the workspace's
    /// <c>downloads\board</c>): nothing is downloaded. With <c>--cancel-ort &lt;seconds&gt;</c> the capture presses [취소]
    /// that long after [설치 시작] and ends well when the card is back where nothing is installed;
    /// <c>--cancel-python &lt;seconds&gt;</c> does the same with the Python card's install (<c>--install</c>).
    /// </summary>
    private static async Task<int> BoardUtilitiesAsync(ShellViewModel shell, ShellHost host, string outDir, string boardHost, bool install, bool remove, string prefix,
        bool installOrt = false, bool removeOrt = false, string? expectRoot = null, double? cancelOrtAfter = null,
        double? cancelPythonAfter = null)
    {
        string Shot(string name) => Path.Combine(outDir, $"{prefix}-{name}.png");
        var log = new List<string>();
        shell.NavigateTo("board");
        var page = (BoardViewModel)shell.CurrentPage!;
        page.Host = boardHost;
        await page.ConnectCommand.ExecuteAsync(null);
        log.Add($"connect: connected={page.IsConnected} error=[{page.ConnectError}] runner={shell.Board.Agent?.RunnerVersion}");
        if (!page.IsConnected)
        {
            File.WriteAllLines(Path.Combine(outDir, prefix + ".txt"), log);
            return 1;
        }
        page.IsUtilitiesTab = true;
        var u = page.Utilities;
        await u.Ready;
        await Settle(shell);
        Save(host, Shot("1-board"));
        string State() => $"state={u.State} chip=[{u.ChipText}] title=[{u.Title}] meta=[{u.Meta}] note=[{u.HeaderNote}] command=[{u.CommandLine}] " +
                          $"help=[{u.CommandHelp}] put=[{u.PutText}] free=[{u.BoardFreeText}] error=[{u.ErrorTitle} {u.ErrorHelp}] problem=[{u.Problem}]";
        log.Add("board: " + State());
        var pythonCancelled = false;
        if (remove && u.State == UtilityCardState.Installed)
        {
            await u.RemoveCommand.ExecuteAsync(null);
            await Settle(shell);
            Save(host, Shot("1b-removed"));
            log.Add("removed: " + State());
        }
        if (install && u.State == UtilityCardState.NotInstalled)
        {
            u.InstallCommand.Execute(null);
            await Settle(shell);
            Save(host, Shot("2-confirm"));
            log.Add("confirm: " + $"download=[{u.DownloadText}] space=[{u.SpaceText} {u.FreeText}] folder=[{u.FolderText}] command=[{u.CommandName}]");
            var started = DateTime.Now;
            var running = u.StartInstallCommand.ExecuteAsync(null);
            var shot = 0;
            if (cancelPythonAfter is { } after)
            {
                await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(after)));
                if (!running.IsCompleted && u.State == UtilityCardState.Installing)
                {
                    await Settle(shell);
                    Save(host, Shot("3-before-cancel"));
                    log.Add($"cancel ({(DateTime.Now - started).TotalSeconds:0.0} s): {State()} steps=[{string.Join(" | ", u.Steps.Select(s => $"{s.Title} {s.State} {s.Right} {s.Detail}"))}]");
                    u.CancelInstallCommand.Execute(null);
                    pythonCancelled = true;
                }
                else
                    log.Add($"cancel: not pressed, the install had ended after {(DateTime.Now - started).TotalSeconds:0.0} s");
            }
            while (!running.IsCompleted)
            {
                await Task.Delay(TimeSpan.FromSeconds(shot == 0 ? 2 : 4));
                if (shot < 3 && u.State == UtilityCardState.Installing)
                {
                    await Settle(shell);
                    Save(host, Shot($"3-installing-{++shot}"));
                    log.Add($"installing: {State()} steps=[{string.Join(" | ", u.Steps.Select(s => $"{s.Title} {s.State} {s.Right} {s.Detail}"))}]");
                }
            }
            await running;
            log.Add($"install took {(DateTime.Now - started).TotalSeconds:0} s");
            await Settle(shell);
            Save(host, Shot("4-after"));
            log.Add("after: " + State());
        }

        var o = u.Ort;
        string OrtState() => $"state={o.State} chip=[{o.ChipText}] title=[{o.Title}] meta=[{o.Meta}] note=[{o.HeaderNote}] put=[{o.PutText}] free=[{o.BoardFreeText}] " +
                             $"python={o.HasPython} downloaded={o.IsDownloaded} open={o.IsOpen} error=[{o.ErrorTitle} {o.ErrorHelp}] problem=[{o.Problem}]";
        string OrtSteps() => string.Join(" | ", o.Steps.Select(s => $"{s.Title} {s.State} {s.Right} {s.Detail}"));
        log.Add($"ort: root={u.Catalog?.Root} " + OrtState());
        // a cancelled Python install ends well when the card is back where nothing is installed
        var ok = cancelPythonAfter is null || !install || (pythonCancelled && u.State == UtilityCardState.NotInstalled);
        if ((installOrt || removeOrt) && (expectRoot is null || u.Catalog?.Root != expectRoot))
        {
            log.Add($"ort: nothing done. The app's folder on the board is {u.Catalog?.Root}; --expect-root says {expectRoot ?? "nothing"}.");
            ok = false;
        }
        else
        {
            if (removeOrt && o.State == UtilityCardState.Installed)
            {
                await o.RemoveCommand.ExecuteAsync(null);
                await Settle(shell);
                Save(host, Shot("5-ort-removed"));
                log.Add("ort removed: " + OrtState());
            }
            if (installOrt && o.State == UtilityCardState.NotInstalled && (!o.IsDownloaded || (!o.HasPython && !u.IsDownloaded)))
            {
                log.Add($"ort: nothing done. The files are not on this PC (onnxruntime · numpy {o.IsDownloaded}, python {u.IsDownloaded}), and a capture downloads none.");
                ok = false;
            }
            else if (installOrt && o.State == UtilityCardState.NotInstalled)
            {
                o.InstallCommand.Execute(null);
                await Settle(shell);
                Save(host, Shot("6-ort-confirm"));
                log.Add($"ort confirm: files=[{string.Join(" | ", o.DownloadLines)}] package=[{o.PackageText}] needs=[{o.NeedsText}] space=[{o.SpaceText} {o.FreeText}] " +
                        $"folder=[{o.FolderText}] python note=[{(o.ShowsPythonNote ? o.PythonNote : "")}]");
                var started = DateTime.Now;
                var running = o.StartInstallCommand.ExecuteAsync(null);
                var shot = 0;
                var cancelled = false;
                if (cancelOrtAfter is { } after)
                {
                    // [취소] in the middle: the card has to come back to "nothing installed" and the board keeps no half of it
                    await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(after)));
                    if (!running.IsCompleted && o.State == UtilityCardState.Installing)
                    {
                        await Settle(shell);
                        Save(host, Shot("7-ort-before-cancel"));
                        log.Add($"ort cancel ({(DateTime.Now - started).TotalSeconds:0.0} s): {OrtState()} steps=[{OrtSteps()}]");
                        o.CancelInstallCommand.Execute(null);
                        cancelled = true;
                    }
                    else
                        log.Add($"ort cancel: not pressed, the install had ended after {(DateTime.Now - started).TotalSeconds:0.0} s");
                }
                while (!running.IsCompleted)
                {
                    await Task.Delay(TimeSpan.FromSeconds(shot == 0 ? 2 : 5));
                    if (shot < 8 && o.State == UtilityCardState.Installing)
                    {
                        await Settle(shell);
                        Save(host, Shot($"7-ort-installing-{++shot}"));
                        log.Add($"ort installing ({(DateTime.Now - started).TotalSeconds:0} s): {OrtState()} steps=[{OrtSteps()}]");
                    }
                }
                await running;
                log.Add($"ort install took {(DateTime.Now - started).TotalSeconds:0} s");
                await Settle(shell);
                Save(host, Shot("8-ort-after"));
                log.Add($"ort after: {OrtState()} steps=[{OrtSteps()}]");
                log.Add($"ort after: snippet help=[{o.SnippetHelp}] python: {State()}");
                ok = cancelOrtAfter is null ? o.State == UtilityCardState.Installed : cancelled && o.State == UtilityCardState.NotInstalled;
            }
        }
        shell.FlushLog();
        log.AddRange(shell.Log.Select(l => "log: " + l.Text));
        await shell.Board.DisconnectAsync();
        File.WriteAllLines(Path.Combine(outDir, prefix + ".txt"), log);
        return ok ? 0 : 1;
    }

    /// <summary>
    /// <c>--board-libraries demo</c>: every state of 보드 › 유틸리티 › 라이브러리 (docs/mockups/mockup-board-libraries.html)
    /// with made-up packages and board answers, no board and no network.
    /// </summary>
    private static async Task<int> BoardLibrariesDemoAsync(ShellViewModel shell, ShellHost host, string outDir, string prefix)
    {
        string Shot(string name) => Path.Combine(outDir, $"{prefix}-{name}.png");
        shell.NavigateTo("board");
        await Settle(shell);
        var page = (BoardViewModel)shell.CurrentPage!;
        page.IsConnected = true;
        page.ChipText = "연결됨";
        page.ChipKind = ChipKind.Ok;
        page.HeaderCaption = "ai-g-topst · 192.168.0.100";
        page.IsUtilitiesTab = true;
        var u = page.Utilities;
        var l = u.Libraries;
        const long Gb = 1L << 30, Mb = 1L << 20;
        var stock = new BoardUtilityState { FreeBytes = (long)(3.0 * Gb), TempFreeBytes = 684 * Mb };
        var python = stock with
        {
            Installed = true, Version = "3.12.16", InstalledAt = DateTimeOffset.Now.Date.AddHours(9).AddMinutes(40), Bytes = 88 * Mb,
            Commands = ["python3.12"], BoardCommands = new Dictionary<string, string> { ["python3"] = "Python 3.10.13" },
        };
        var sonames = new Dictionary<string, string>
        {
            ["libc.so.6"] = "/lib/libc.so.6", ["libssl.so.3"] = "/usr/lib/libssl.so.3", ["libcrypto.so.3"] = "/usr/lib/libcrypto.so.3",
            ["libstdc++.so.6"] = "/usr/lib/libstdc++.so.6", ["libgcc_s.so.1"] = "/lib/libgcc_s.so.1", ["libz.so.1"] = "/lib/libz.so.1",
        };
        BoardLibraryFacts Facts(bool hasPython, params BoardLibraryInfo[] installed) => new()
        {
            SoNames = sonames, HasPython = hasPython, FreeBytes = (long)(3.0 * Gb), Glibc = new Version(2, 35), CxxGcc = 11, Installed = installed,
        };
        var noPython = Facts(false);
        var withPython = Facts(true);

        DebPackage Deb(string name, string version, string description, long size, string depends, string source) => new()
        {
            Name = name, Version = version, Architecture = "arm64", Section = "libs", Source = source, Description = description, Size = size,
            Filename = $"pool/main/{source[0]}/{source}/{name}_{version}_arm64.deb", Suite = "jammy", Depends = UbuntuArchive.ParseRelations(depends),
        };
        var libc6 = Deb("libc6", "2.35-0ubuntu3.8", "GNU C Library: Shared libraries", 2_900_000, "", "glibc");
        var libssl3 = Deb("libssl3", "3.0.2-0ubuntu1.18", "Secure Sockets Layer toolkit - shared libraries", 1_150_000, "libc6 (>= 2.34)", "openssl");
        var cjson = Deb("libcjson1", "1.7.15-1", "Ultralightweight JSON parser in ANSI C", 15_400, "libc6 (>= 2.17)", "cjson");
        var mosq = Deb("libmosquitto1", "2.0.11-1ubuntu1", "MQTT version 5.0/3.1.1/3.1 client library", 62_300, "libc6 (>= 2.34), libcjson1 (>= 1.7.14), libssl3 (>= 3.0.0~~alpha1)", "mosquitto");
        var mosqDev = Deb("libmosquitto-dev", "2.0.11-1ubuntu1", "MQTT version 5.0/3.1.1/3.1 client library, development files", 40_100, "libmosquitto1 (= 2.0.11-1ubuntu1)", "mosquitto")
            with { Section = "libdevel" };
        var pahoC = Deb("libpaho-mqtt1.3", "1.3.9-1", "Eclipse Paho MQTT C client library", 101_000, "libc6 (>= 2.34), libssl3 (>= 3.0.0~~alpha1)", "paho.mqtt.c");
        var pahoCpp = Deb("libpaho-mqttpp3-1", "1.2.0-2", "Eclipse Paho MQTT C++ client library", 168_000, "libc6 (>= 2.17), libpaho-mqtt1.3 (>= 1.3.8), libstdc++6 (>= 12)", "paho.mqtt.cpp");

        LibraryCandidate C(DebPackage p, DebClosure closure, DebPackage? dev, BoardLibraryFacts facts) => new()
        {
            Kind = LibraryKind.C, Name = p.Name, Version = DebVersion.Upstream(p.Version), Summary = p.Description, Package = p, Closure = closure,
            Development = dev, Fit = BoardLibraryFinder.Estimate(closure, facts), DownloadBytes = closure.DownloadBytes,
        };
        var mosquitto = C(mosq, new DebClosure(mosq, [mosq, cjson], [libc6, libssl3], [], []), mosqDev, withPython);
        var pahoMqttCpp = C(pahoCpp, new DebClosure(pahoCpp, [pahoCpp, pahoC], [libc6, libssl3], [], []), null, withPython);
        var paho = BoardLibraryFinder.Candidate(new PyPackage("paho-mqtt", "2.2.0", "MQTT version 5.0/3.1.1 client class", "EPL-2.0 OR BSD-3-Clause",
            "paho_mqtt-2.2.0-py3-none-any.whl", 77_202, [], "https://pypi.org/project/paho-mqtt/2.2.0/"));
        var found = new[] { mosquitto, paho, pahoMqttCpp };

        var installedMosq = new BoardLibraryInfo
        {
            Id = "libmosquitto1", Kind = "c", Title = "libmosquitto1", Version = "2.0.11", Source = "ubuntu-22.04",
            Packages = ["libmosquitto1 2.0.11-1ubuntu1", "libcjson1 1.7.15-1"], LibDirs = ["/opt/topst-toolkit/libs/libmosquitto1/usr/lib/aarch64-linux-gnu"],
            Installed = DateTimeOffset.Now.Date.AddHours(10).AddMinutes(12).ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture),
            Bytes = 182_000, BoardBytes = 196 * 1024,
        };
        var installedPaho = new BoardLibraryInfo
        {
            Id = "py-paho-mqtt", Kind = "python", Title = "paho-mqtt", Version = "2.2.0", Source = "pypi", Packages = ["paho_mqtt-2.2.0-py3-none-any.whl"],
            Imports = ["paho"], Installed = DateTimeOffset.Now.Date.AddHours(10).AddMinutes(14).ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture),
            Bytes = 77_202, BoardBytes = 412 * 1024,
        };
        var installedMylib = new BoardLibraryInfo
        {
            Id = "mylib", Kind = "c", Title = "mylib", Version = "1.0.0", Source = "build", LibDirs = ["/opt/topst-toolkit/libs/mylib/lib"],
            Installed = DateTimeOffset.Now.Date.AddHours(10).AddMinutes(31).ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture),
            Bytes = 118_000, BoardBytes = 124 * 1024,
        };
        var flags = new Dictionary<string, string>
        {
            ["libmosquitto1"] = @"-I""C:\TOPST\board-sysroot\usr\include"" -L""C:\TOPST\board-sysroot\usr\lib\aarch64-linux-gnu"" -Wl,-rpath-link,""C:\TOPST\board-sysroot\usr\lib\aarch64-linux-gnu"" -lmosquitto",
            ["mylib"] = @"-I""C:\TOPST\board-sysroot\usr\include"" -L""C:\TOPST\board-sysroot\usr\lib"" -Wl,-rpath-link,""C:\TOPST\board-sysroot\usr\lib"" -lmylib",
        };
        var buildSources = new Dictionary<string, string> { ["mylib"] = @"D:\work\mylib" };
        var notes = new List<string>();
        void Note(string name) => notes.Add($"{name}: state={l.State} put=[{l.PutText}] head=[{l.ResultsHead}] fit=[{l.FitText}] with=[{l.WithText}] onboard=[{l.OnBoardText}] " +
                                             $"where=[{l.WhereText}] register=[{l.RegisterText}] dev=[{l.DevelopmentText}] error=[{l.ErrorTitle} {l.ErrorHelp}] " +
                                             $"results=[{string.Join(" | ", l.Results.Select(r => $"{r.Title} {r.FitText} {r.Detail}"))}] " +
                                             $"installed=[{string.Join(" | ", l.Installed.Select(r => $"{r.Title} {r.Detail} {r.BuildFlags} rebuild={r.CanRebuild}"))}] " +
                                             $"missing=[{l.MissingTitle} / {l.MissingText}] source=[{l.SourcePathText} {l.SourceKindText} {l.SourceProblem}] " +
                                             $"tools={l.NeedsBuildTools} [{l.CxxPartText} {l.CxxPartSize} {l.BuildToolsDownloadText}] chip=[{l.ChipText} / {l.FailedChipText}] " +
                                             $"log=[{l.BuildLog1} / {l.BuildLog2}] steps=[{string.Join(" | ", l.Steps.Select(s => $"{s.Title} {s.State} {s.Right}"))}] task=[{shell.TaskTitle} {shell.TaskDetail}]");

        // ① a stock board: Python's card open (not installed), the library card empty
        u.ShowForCapture(UtilityCardState.NotInstalled, stock);
        l.ShowForCapture(LibraryCardState.Idle, noPython);
        await Settle(shell);
        Save(host, Shot("1-empty-stock"));
        Note("1-empty-stock");
        // ① with the app's Python: it shrinks to its pill
        u.ShowForCapture(UtilityCardState.Installed, python);
        l.ShowForCapture(LibraryCardState.Idle, withPython);
        await Settle(shell);
        Save(host, Shot("1b-empty"));
        Note("1b-empty");
        // the first search fetches the Ubuntu index
        l.ShowForCapture(LibraryCardState.Searching, withPython, "mqtt");
        await Settle(shell);
        Save(host, Shot("1c-searching"));
        // ② found
        l.ShowForCapture(LibraryCardState.Results, withPython, "mqtt", found);
        await Settle(shell);
        Save(host, Shot("2-found"));
        Note("2-found");
        u.ShowForCapture(UtilityCardState.NotInstalled, stock);
        l.ShowForCapture(LibraryCardState.Results, noPython, "mqtt", found);
        await Settle(shell);
        Save(host, Shot("2b-found-no-python"));
        Note("2b-found-no-python");
        u.ShowForCapture(UtilityCardState.Installed, python);
        // ③ confirm: C/C++ and Python
        l.ShowForCapture(LibraryCardState.Confirm, withPython, "mqtt", found, mosquitto);
        await Settle(shell);
        Save(host, Shot("3-confirm"));
        Note("3-confirm");
        l.ShowForCapture(LibraryCardState.Confirm, withPython, "mqtt", found, paho);
        await Settle(shell);
        Save(host, Shot("3b-confirm-python"));
        Note("3b-confirm-python");
        // ④ nothing prebuilt: compile the source? (no folder yet, a CMake folder, a ./configure folder; the tools the first time)
        var mylib = new SourceFolder(@"D:\work\mylib", SourceKind.CMake, "mylib", "1.0.0", 0, 42);
        var autolib = new SourceFolder(@"D:\work\autolib", SourceKind.Configure, "autolib", "", 12, 0);
        l.ShowForCapture(LibraryCardState.Missing, withPython, "mylib", needsTools: true);
        await Settle(shell);
        Save(host, Shot("4-missing"));
        Note("4-missing");
        l.ShowForCapture(LibraryCardState.Missing, withPython, "mylib", source: mylib, needsTools: true);
        await Settle(shell);
        Save(host, Shot("4b-missing-source"));
        Note("4b-missing-source");
        l.ShowForCapture(LibraryCardState.Missing, withPython, "autolib", source: autolib, needsTools: false);
        await Settle(shell);
        Save(host, Shot("4c-missing-configure"));
        Note("4c-missing-configure");
        // ⑤ compiling (the mockup's 26 / 42), then a compile error
        var built = new LibraryCandidate { Kind = LibraryKind.C, Name = "mylib", Version = "1.0.0", Summary = "직접 빌드", Build = mylib, IdOverride = "mylib" };
        shell.BeginTask("mylib 컴파일 중");
        l.ShowForCapture(LibraryCardState.Installing, withPython, "mylib", candidate: built, source: mylib, needsTools: true, steps: vm =>
        {
            vm.MarkForCapture("source", StepState.Ok, "확인됨");
            vm.MarkForCapture("tools", StepState.Ok, "54 MB 받음");
            vm.ProgressForCapture("configure", 0, 0);
            vm.ProgressForCapture("compile", 26, 42);
            vm.BuildLineForCapture("[25/42] Building CXX object CMakeFiles/mylib.dir/src/parser.cpp.o");
            vm.BuildLineForCapture("[26/42] Building CXX object CMakeFiles/mylib.dir/src/codec.cpp.o");
        });
        await Settle(shell);
        Save(host, Shot("5c-compiling"));
        Note("5c-compiling");
        shell.EndTask("준비됨");
        l.ShowForCapture(LibraryCardState.Failed, withPython, "mylib", candidate: built, source: mylib, needsTools: false, failedStage: "compile",
            error: "컴파일하지 못했어요.", help: "D:/work/mylib/src/codec.cpp:12:5: error: 'encode' was not declared in this scope 전체 내용은 로그에 있어요.", steps: vm =>
            {
                vm.MarkForCapture("source", StepState.Ok, "확인됨");
                vm.ProgressForCapture("configure", 0, 0);
                vm.ProgressForCapture("compile", 3, 42);
                vm.MarkForCapture("compile", StepState.Bad, "3 / 42");
                vm.BuildLineForCapture("FAILED: CMakeFiles/mylib.dir/src/codec.cpp.o");
                vm.BuildLineForCapture("D:/work/mylib/src/codec.cpp:12:5: error: 'encode' was not declared in this scope");
            });
        await Settle(shell);
        Save(host, Shot("5d-compile-failed"));
        Note("5d-compile-failed");
        shell.EndTask("준비됨");
        // putting it there, and a library that turned out not to fit
        l.ShowForCapture(LibraryCardState.Installing, withPython, "mqtt", found, mosquitto, steps: vm =>
        {
            vm.ProgressForCapture("download", 77_700, 77_700);
            vm.MarkForCapture("fit", StepState.Ok, "glibc 2.34까지만 요구 · C++ 쓰지 않음");
            vm.ProgressForCapture("upload", 41_000, 74_000);
        });
        await Settle(shell);
        Save(host, Shot("5-installing"));
        Note("5-installing");
        l.ShowForCapture(LibraryCardState.Failed, withPython, "mqtt", found, mosquitto, error: "보드와 맞지 않아서 넣지 않았어요.",
            help: "보드의 libssl.so.3보다 새 판을 요구해요: OPENSSL_3.0.9. 보드는 그대로예요.", steps: vm =>
            {
                vm.ProgressForCapture("download", 77_700, 77_700);
                vm.ProgressForCapture("fit", 0, 0);
                vm.MarkForCapture("fit", StepState.Bad, "");
            });
        await Settle(shell);
        Save(host, Shot("5b-failed"));
        Note("5b-failed");
        // ⑥ what the app put on the board, a library compiled here among them ([다시 빌드])
        l.ShowForCapture(LibraryCardState.Idle, Facts(true, installedMosq, installedMylib, installedPaho), flags: flags, buildSources: buildSources);
        await Settle(shell);
        Save(host, Shot("6-list"));
        Note("6-list");
        // 설정 › 구성 요소: the compile tools among the components (installed only when first needed)
        shell.NavigateTo("settings");
        await Settle(shell);
        if (shell.CurrentPage is SettingsViewModel settings)
        {
            settings.ShowComponentsTab();
            settings.OnShown();
            await Settle(shell);
            Save(host, Shot("7-components"));
            notes.AddRange(shell.Components.Rows.Select(r => $"component {r.Id}: source={r.Source} required={r.RequiredText} download={r.DownloadText} contents=[{r.Contents}]"));
        }
        File.WriteAllLines(Path.Combine(outDir, prefix + ".txt"), notes);
        return 0;
    }

    /// <summary>
    /// <c>--board-libraries &lt;address&gt; [--search WORD] [--put NAME,NAME] [--build-source FOLDER] [--rebuild] [--remove]</c>:
    /// the library card with the real board — what the app put there; <c>--search</c> finds a word; <c>--put</c> finds each
    /// name and puts it on the board for real ([넣기] → [넣기 시작]); <c>--build-source</c> compiles that folder and puts it
    /// there; <c>--rebuild</c> presses [다시 빌드] on each library built on this PC; <c>--remove</c> then takes every
    /// library the app put there off again ([지우기]).
    /// </summary>
    private static async Task<int> BoardLibrariesAsync(ShellViewModel shell, ShellHost host, string outDir, string boardHost, string? search, string? put, string? build,
        bool rebuild, bool remove, string prefix)
    {
        string Shot(string name) => Path.Combine(outDir, $"{prefix}-{name}.png");
        var log = new List<string>();
        shell.NavigateTo("board");
        var page = (BoardViewModel)shell.CurrentPage!;
        page.Host = boardHost;
        await page.ConnectCommand.ExecuteAsync(null);
        log.Add($"connect: connected={page.IsConnected} error=[{page.ConnectError}] runner={shell.Board.Agent?.RunnerVersion}");
        if (!page.IsConnected)
        {
            File.WriteAllLines(Path.Combine(outDir, prefix + ".txt"), log);
            return 1;
        }
        page.IsUtilitiesTab = true;
        var u = page.Utilities;
        var l = u.Libraries;
        await u.Ready;
        await Settle(shell);
        Save(host, Shot("1-board"));
        string State() => $"state={l.State} put=[{l.PutText}] problem=[{l.Problem}] error=[{l.ErrorTitle} {l.ErrorHelp}] python={l.HasPython} " +
                          $"installed=[{string.Join(" | ", l.Installed.Select(r => $"{r.Info.Id}: {r.Title} · {r.Detail} · dirs={string.Join(',', r.Info.LibDirs)} · imports={string.Join(',', r.Info.Imports)} · flags={r.BuildFlags}"))}]";
        string Results() => $"head=[{l.ResultsHead}] missing=[{l.MissingTitle}] results=[{string.Join(" | ", l.Results.Select(r => $"{r.Title} [{r.KindText}/{r.SourceText}] {r.FitText} · {r.Detail}"))}]";
        log.Add($"board: {State()} glibc={l.Facts?.Glibc} gcc={l.Facts?.CxxGcc} sonames={l.Facts?.SoNames.Count} free={l.Facts?.FreeBytes}");
        var shot = 2;
        if (search is not null)
        {
            l.Query = search;
            var started = DateTime.Now;
            await l.SearchCommand.ExecuteAsync(null);
            log.Add($"search '{search}' took {(DateTime.Now - started).TotalSeconds:0.0} s: {Results()}");
            await Settle(shell);
            Save(host, Shot($"{shot++}-found-{search}"));
        }
        foreach (var name in (put ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            l.Query = name;
            await l.SearchCommand.ExecuteAsync(null);
            log.Add($"search '{name}': {Results()}");
            var row = l.Results.FirstOrDefault(r => r.Candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (row is null)
            {
                log.Add($"put {name}: not among the results");
                continue;
            }
            l.PutCommand.Execute(row);
            await Settle(shell);
            Save(host, Shot($"{shot++}-confirm-{name}"));
            log.Add($"confirm {name}: download=[{l.DownloadText}] with=[{l.WithText}] onboard=[{l.OnBoardText}] fit=[{l.FitText}] where=[{l.WhereText}] " +
                    $"register=[{l.RegisterText}] dev=[{l.DevelopmentText}] wantsDev={l.WantsDevelopment}");
            var started = DateTime.Now;
            var running = l.StartPutCommand.ExecuteAsync(null);
            var shots = 0;
            while (!running.IsCompleted)
            {
                await Task.Delay(TimeSpan.FromSeconds(shots == 0 ? 1.5 : 3));
                if (shots < 2 && l.State == LibraryCardState.Installing)
                {
                    await Settle(shell);
                    Save(host, Shot($"{shot++}-putting-{name}-{++shots}"));
                    log.Add($"putting {name}: {l.ChipText} steps=[{string.Join(" | ", l.Steps.Select(s => $"{s.Title} {s.State} {s.Right} {s.Detail}"))}]");
                }
            }
            await running;
            log.Add($"put {name} took {(DateTime.Now - started).TotalSeconds:0.0} s; steps=[{string.Join(" | ", l.Steps.Select(s => $"{s.Title} {s.State} {s.Right}"))}]");
            await Settle(shell);
            Save(host, Shot($"{shot++}-after-{name}"));
            log.Add($"after {name}: {State()}");
            if (l.State == LibraryCardState.Failed)
                l.CloseErrorCommand.Execute(null);
        }
        // --build-source <folder>: ④ for the folder's name, the folder picked, [컴파일해서 넣기] → ⑤ → ⑥
        if (build is not null)
        {
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(build)));
            l.Query = name;
            await l.SearchCommand.ExecuteAsync(null);
            log.Add($"search '{name}': {Results()}");
            if (l.State != LibraryCardState.Missing)
                l.CompileInsteadCommand.Execute(null);
            await Settle(shell);
            Save(host, Shot($"{shot++}-missing-{name}"));
            await l.PickSourceCommand.ExecuteAsync(null);
            log.Add($"source: {l.SourcePathText} [{l.SourceKindText}] problem=[{l.SourceProblem}] tools={l.NeedsBuildTools} " +
                    $"[{l.CxxPartText} · {l.CxxPartSize} · {l.BuildToolsDownloadText}]");
            await Settle(shell);
            Save(host, Shot($"{shot++}-source-{name}"));
            var started = DateTime.Now;
            var running = l.StartBuildCommand.ExecuteAsync(null);
            var shots = 0;
            string Steps() => string.Join(" | ", l.Steps.Select(s => $"{s.Title} {s.State} {s.Right} {s.Detail}"));
            while (!running.IsCompleted)
            {
                await Task.Delay(TimeSpan.FromSeconds(shots == 0 ? 1.0 : 2.5));
                if (shots < 3 && l.State == LibraryCardState.Installing)
                {
                    await Settle(shell);
                    Save(host, Shot($"{shot++}-building-{name}-{++shots}"));
                    log.Add($"building {name}: {l.ChipText} steps=[{Steps()}] log=[{l.BuildLog2}] task=[{shell.TaskTitle} {shell.TaskDetail}]");
                }
            }
            await running;
            log.Add($"build {name} took {(DateTime.Now - started).TotalSeconds:0.0} s; steps=[{Steps()}] error=[{l.ErrorTitle} {l.ErrorHelp}] task=[{shell.TaskTitle} {shell.TaskDetail}]");
            await Settle(shell);
            Save(host, Shot($"{shot++}-after-build-{name}"));
            log.Add($"after build {name}: {State()}");
            if (l.State == LibraryCardState.Failed)
                l.CloseErrorCommand.Execute(null);
        }
        // --rebuild: [다시 빌드] on each library built on this PC (the same source compiled again, the board's copy replaced)
        if (rebuild)
        {
            foreach (var row in l.Installed.Where(r => r.CanRebuild).ToList())
            {
                var started = DateTime.Now;
                await l.RebuildCommand.ExecuteAsync(row);
                log.Add($"rebuild {row.Info.Id} took {(DateTime.Now - started).TotalSeconds:0.0} s; steps=[{string.Join(" | ", l.Steps.Select(s => $"{s.Title} {s.State} {s.Right}"))}] " +
                        $"error=[{l.ErrorTitle} {l.ErrorHelp}] task=[{shell.TaskTitle} {shell.TaskDetail}]");
                await Settle(shell);
                Save(host, Shot($"{shot++}-rebuilt-{row.Info.Id}"));
                log.Add($"after rebuild {row.Info.Id}: {State()}");
                if (l.State == LibraryCardState.Failed)
                    l.CloseErrorCommand.Execute(null);
            }
        }
        if (remove)
        {
            foreach (var row in l.Installed.ToList())
            {
                await l.RemoveCommand.ExecuteAsync(row);
                log.Add($"removed {row.Info.Id}: {State()}");
            }
            await Settle(shell);
            Save(host, Shot($"{shot}-removed"));
        }
        shell.FlushLog();
        log.AddRange(shell.Log.Select(x => "log: " + x.Text));
        await shell.Board.DisconnectAsync();
        File.WriteAllLines(Path.Combine(outDir, prefix + ".txt"), log);
        return 0;
    }

    /// <summary>
    /// <c>--update demo</c>: every state of the update pill and card (docs/mockups/mockup-update.html) with a made-up
    /// release 0.2.0, no network.
    /// </summary>
    private static async Task<int> UpdateDemoAsync(ShellViewModel shell, AppServices services, ShellHost host, string outDir, string prefix)
    {
        string Shot(string name) => Path.Combine(outDir, $"{prefix}-{name}.png");
        var manifest = new TopstToolkit.Core.Updates.UpdateManifest
        {
            Product = TopstToolkit.Core.Updates.UpdateManifest.ProductName,
            Version = "0.2.0",
            Released = "2026-12-01",
            Installer = new TopstToolkit.Core.Updates.UpdateInstaller { Url = "https://example.invalid/TOPST-Toolkit-Setup-0.2.0.exe", Size = 59_037_652, Sha256 = new string('0', 64) },
            Notes = ["보드 화면에서 영상 실행을 멈췄다가 이어서 볼 수 있어요", "모델 모음에 YOLO11 모델 12개를 더했어요", "결과 화면이 더 빨리 열려요"],
        };
        services.Settings.UpdateCheckedAt = DateTimeOffset.Now.Date.AddHours(14).AddMinutes(2);
        UpdateViewModel Fresh(TopstToolkit.Core.Updates.SetupRecord? setup)
        {
            shell.Update = new UpdateViewModel(services, shell, null, setup, closeApp: () => { });
            return shell.Update;
        }
        var setup = new TopstToolkit.Core.Updates.SetupRecord(true, "0.1.0");

        Fresh(setup).ShowForCapture(UpdateStage.UpToDate, manifest);
        shell.OpenUpdateCommand.Execute(null);
        await Settle(shell);
        Save(host, Shot("1-up-to-date"));

        Fresh(setup).ShowForCapture(UpdateStage.Available, manifest);
        shell.NavigateTo("home");
        await Settle(shell);
        Save(host, Shot("2-found-home"));
        shell.OpenUpdateCommand.Execute(null);
        await Settle(shell);
        Save(host, Shot("3-offer"));

        Fresh(setup).ShowForCapture(UpdateStage.Downloading, manifest, progress: 0.42);
        await Settle(shell);
        Save(host, Shot("4-downloading"));
        Fresh(setup).ShowForCapture(UpdateStage.Ready, manifest);
        await Settle(shell);
        Save(host, Shot("5-ready"));
        Fresh(setup).ShowForCapture(UpdateStage.Updated, manifest, took: TimeSpan.FromSeconds(72));
        await Settle(shell);
        Save(host, Shot("6-updated"));
        Fresh(setup).ShowForCapture(UpdateStage.Failed, manifest, TopstToolkit.Core.Updates.UpdateProblem.Mismatch);
        await Settle(shell);
        Save(host, Shot("7-mismatch"));
        Fresh(setup).ShowForCapture(UpdateStage.Failed, manifest, installFailed: true);
        await Settle(shell);
        Save(host, Shot("8-install-failed"));
        Fresh(null).ShowForCapture(UpdateStage.Available, manifest with { Page = "https://example.invalid/topst-toolkit" });
        await Settle(shell);
        Save(host, Shot("9-not-installed"));
        Fresh(new TopstToolkit.Core.Updates.SetupRecord(false, "0.1.0")).ShowForCapture(UpdateStage.Ready, manifest);
        await Settle(shell);
        Save(host, Shot("10-ready-just-me"));

        // the patch (only the files that changed, design §7.5 "차등 패치"), and the installer after a patch was undone
        Fresh(setup).ShowForCapture(UpdateStage.Available, manifest, asPatch: true);
        await Settle(shell);
        Save(host, Shot("11-patch-offer"));
        Fresh(setup).ShowForCapture(UpdateStage.Downloading, manifest, progress: 0.42, asPatch: true);
        await Settle(shell);
        Save(host, Shot("12-patch-downloading"));
        Fresh(setup).ShowForCapture(UpdateStage.Ready, manifest, asPatch: true);
        await Settle(shell);
        Save(host, Shot("13-patch-ready"));
        Fresh(setup).ShowForCapture(UpdateStage.Starting, manifest, asPatch: true);
        await Settle(shell);
        Save(host, Shot("14-patch-applying"));
        Fresh(setup).ShowForCapture(UpdateStage.Available, manifest, patchUndone: true);
        await Settle(shell);
        Save(host, Shot("15-patch-undone"));
        Fresh(setup).ShowForCapture(UpdateStage.Failed, manifest, TopstToolkit.Core.Updates.UpdateProblem.SetupNotStarted, asPatch: true);
        await Settle(shell);
        Save(host, Shot("16-patch-declined"));
        return 0;
    }

    /// <summary>
    /// <c>--update e2e</c>: the real thing, from an app Setup installed (a test install): looks at <c>TOPST_UPDATE_URL</c>,
    /// downloads the installer, hands over to Setup and ends, as the window would close. Setup installs and starts the app
    /// again (on the same desktop: run this on a desktop nobody sees). Writes <c>&lt;prefix&gt;.txt</c> with what happened.
    /// With a patch on offer the patch is downloaded and swapped instead, and the app starts itself again; a patch that is
    /// undone goes on with the installer.
    /// </summary>
    private static async Task<int> UpdateEndToEndAsync(string outDir, string prefix)
    {
        var log = new StringBuilder();
        void Note(string line)
        {
            log.AppendLine($"{DateTime.Now:HH:mm:ss.fff} {line}");
            File.WriteAllText(Path.Combine(outDir, prefix + ".txt"), log.ToString(), new UTF8Encoding(false));
        }
        string Shot(string name) => Path.Combine(outDir, $"{prefix}-{name}.png");

        var services = AppServices.Create(); // TOPST_SETTINGS: the test's settings and workspace, the ones the app started again finds
        services.Dialogs = new SilentDialogs();
        var shell = new ShellViewModel(services);
        var host = new ShellHost { DataContext = shell, Width = Width, Height = Height };
        var closed = false;
        shell.Update = new UpdateViewModel(services, shell, TopstToolkit.Core.Updates.UpdateSource.Find(), TopstToolkit.Core.Updates.SetupRecord.Read(),
            closeApp: () => closed = true);
        var update = shell.Update;
        Note($"app {AppServices.AppVersion} at {AppContext.BaseDirectory} · setup record {TopstToolkit.Core.Updates.SetupRecord.Read()} · updates folder {update.Folder}");

        await update.CheckNowCommand.ExecuteAsync(null);
        Note($"check: stage {update.Stage} · {update.Headline} · {update.Lead}");
        shell.OpenUpdateCommand.Execute(null);
        await Settle(shell);
        Save(host, Shot("1-check"));
        if (update.Stage == UpdateStage.Available)
        {
            var mid = false;
            void OnProgress(object? sender, PropertyChangedEventArgs e)
            {
                if (!mid && e.PropertyName == nameof(UpdateViewModel.Progress) && update.Progress is > 0.3 and < 0.9)
                {
                    mid = true;
                    Save(host, Shot("2-downloading"));
                }
            }
            update.PropertyChanged += OnProgress;
            await update.DownloadAsync();
            update.PropertyChanged -= OnProgress;
            Note($"download: stage {update.Stage} · {update.Headline} · {update.Lead} · {update.ProgressText}");
            await Settle(shell);
            Save(host, Shot("3-downloaded"));
        }
        if (update.Stage != UpdateStage.Ready)
        {
            Note("stopped: nothing to install");
            return 1;
        }
        await update.InstallAsync();
        Note($"install: closed={closed} stage {update.Stage} · {update.Headline} · {update.Lead}");
        if (!closed && !update.IsPatch && update.Stage is UpdateStage.Available or UpdateStage.Ready)
        {
            // the patch was undone (design §7.5 "차등 패치"): on with the installer, as the user would
            Note($"fallback: stage {update.Stage} · {update.PrimaryHelp}");
            await Settle(shell);
            Save(host, Shot("4-patch-undone"));
            if (update.Stage == UpdateStage.Available)
            {
                await update.DownloadAsync();
                Note($"download: stage {update.Stage} · {update.Headline} · {update.ProgressText}");
            }
            if (update.Stage == UpdateStage.Ready)
            {
                await update.InstallAsync();
                Note($"install: closed={closed} stage {update.Stage} · {update.Headline} · {update.Lead}");
            }
        }
        return closed ? 0 : 1;
    }

    private static async Task Settle(ShellViewModel shell)
    {
        for (var i = 0; i < 3; i++)
        {
            switch (shell.CurrentPage)
            {
                case DataViewModel data: await data.Ready; break;
                case ResultViewModel result: await result.Ready; break;
                case PerfViewModel perf: await perf.Refreshed; break;
            }
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
        shell.FlushLog();
    }

    /// <summary>
    /// A confirm dialog as the window shows it: the screen under it dimmed, the card in its middle
    /// (<see cref="Dialogs.ConfirmWindow"/> draws the same veil over the window).
    /// </summary>
    private static void SaveConfirm(FrameworkElement host, ConfirmRequest request, string path)
    {
        host.Measure(new Size(Width, Height));
        host.Arrange(new Rect(0, 0, Width, Height));
        host.UpdateLayout();
        host.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        var k = StillScale;
        var under = new RenderTargetBitmap((int)Math.Round(Width * k), (int)Math.Round(Height * k), 96 * k, 96 * k, PixelFormats.Pbgra32);
        under.Render(host);
        var stage = new System.Windows.Controls.Grid { Width = Width, Height = Height };
        stage.Children.Add(new System.Windows.Controls.Image { Source = under, Stretch = Stretch.Fill });
        stage.Children.Add(new System.Windows.Controls.Border { Background = Dialogs.ConfirmWindow.DimBrush });
        // the window keeps this margin around the card for its shadow; the card sits in the middle of the window
        stage.Children.Add(new Dialogs.ConfirmCard { DataContext = request, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(36, 26, 36, 46) });
        Save(stage, path);
        // the window itself reads (its XAML), without being shown
        new Dialogs.ConfirmWindow(request, null).Close();
    }

    private static void Save(FrameworkElement element, string path, double? scale = null)
    {
        element.Measure(new Size(Width, Height));
        element.Arrange(new Rect(0, 0, Width, Height));
        element.UpdateLayout();
        // let bindings, templates and item containers settle before drawing
        element.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        element.UpdateLayout();

        var k = scale ?? StillScale;
        var bitmap = new RenderTargetBitmap((int)Math.Round(Width * k), (int)Math.Round(Height * k), 96 * k, 96 * k, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    /// <summary>The three projects shown in docs\mockups: a built YOLOv5, an SSD that needs a rebuild, a built classifier.</summary>
    private static void SeedDemoProjects(ProjectStore store)
    {
        var now = DateTimeOffset.Now;

        var flowers = store.Create("꽃 분류 실습", AppServices.AppVersion, "0.9.9", now.AddDays(-2));
        PresetCatalog.Find("classification-imagenet")!.ApplyTo(flowers);
        flowers.Model = new ProjectModel { Source = @"C:\Users\학생\Downloads\mobilenetv2-10.onnx", Staged = "inputs/model/mobilenetv2-10.onnx", Format = "onnx", SizeBytes = 13_963_115 };
        flowers.Headline = new ProjectHeadline { InferenceTimeMs = 1.197, CompatibleLayers = 66, TotalLayers = 66, WeightBytes = 3_555_840, BuiltAt = now.AddDays(-2), ExportedAt = now.AddDays(-2) };
        store.Save(flowers, now.AddDays(-2));

        var parking = store.Create("주차장 차량 검출", AppServices.AppVersion, "0.9.9", now.AddDays(-1));
        PresetCatalog.Find("ssd-anchor")!.ApplyTo(parking);
        parking.Model = new ProjectModel { Source = @"D:\모델\mb2-ssd-lite.onnx", Staged = "inputs/model/mb2-ssd-lite.onnx", Format = "onnx", SizeBytes = 13_563_314 };
        parking.Headline = new ProjectHeadline { InferenceTimeMs = 2.014, CompatibleLayers = 123, TotalLayers = 123, BuiltAt = now.AddDays(-1), NeedsRebuild = true };
        store.Save(parking, now.AddDays(-1));

        var yolo = store.Create("yolov5m 데모", AppServices.AppVersion, "0.9.9", now);
        PresetCatalog.Find("pytorch-yolo-v5")!.ApplyTo(yolo);
        yolo.Model = new ProjectModel { Source = @"C:\models\yolov5m_extracted.onnx", Staged = "inputs/model/yolov5m_extracted.onnx", Format = "onnx", SizeBytes = 84_762_489 };
        yolo.Headline = new ProjectHeadline { InferenceTimeMs = 30.017, CompatibleLayers = 273, TotalLayers = 273, WeightBytes = 21_300_000, BuiltAt = now };
        store.Save(yolo, now);
    }
}
