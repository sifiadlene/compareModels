using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;
using ComparisonCore;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;

namespace CompareModels.WinUI;

public sealed partial class MainWindow : Window
{
    private readonly ComparisonWorkflow? _workflow;
    private CancellationTokenSource? _operation;
    private ContentDialog? _confirmation;
    private bool _closeRequested;
    private Guid? _savedTaskId;
    private bool _refreshingTasks;
    private TaskCompletionSource<bool>? _approval;
    private HistoryRow[] _historyRows = [];
    private bool _refreshingHistory;
    private string _diffText = "Not available.";

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    internal MainWindow(Func<ComparisonWorkflow> openWorkflow)
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        double scale = GetDpiForWindow(Win32Interop.GetWindowFromWindowId(AppWindow.Id)) / 96.0;
        // Fit the preferred size inside the display's work area so the wizard's footer stays reachable.
        var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int width = Math.Min((int)(1320 * scale), work.Width);
        int height = Math.Min((int)(860 * scale), work.Height);
        AppWindow.MoveAndResize(new RectInt32(work.X + (work.Width - width) / 2, work.Y + (work.Height - height) / 2, width, height));
        StatusText.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => UpdateStatusSeverity());
        SetDiff("Not available.");
        Closed += (_, args) =>
        {
            if (_operation is { } operation)
            {
                args.Handled = true;
                _closeRequested = true;
                _confirmation?.Hide();
                _approval?.TrySetResult(false);
                operation.Cancel();
                return;
            }
            _workflow?.Dispose();
        };
        try
        {
            _workflow = openWorkflow();
            RefreshHistory();
            RefreshTasks(null, load: false);
            RefreshConfigurations();
            RefreshControls();
        }
        catch (Exception exception)
        {
            PrepareButton.IsEnabled = false;
            StatusText.Text = $"Could not open local history ({exception.GetType().Name}).";
        }
        if (History.SelectedItem is not null)
        {
            ShowDetail();
        }
        else
        {
            ShowWizard(0);
        }
    }

    // Narrow windows (for example a small work area at high scaling) get a slimmer history pane, and the content panels
    // scroll horizontally instead of clipping fixed-width fields. Wide windows keep wrapping text without horizontal scrolling.
    private void Shell_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        bool narrow = args.NewSize.Width < 960;
        HistoryColumn.Width = new GridLength(narrow ? 240 : 320);
        // Results panels keep wrapping text; only their fixed-width Run selector shrinks. Wizard steps cap their content
        // width, so they can scroll horizontally without turning paragraphs into single lines.
        EventRun.MinWidth = narrow ? 0 : 420;
        foreach (var panel in new[] { TaskStep, ConfigurationStep, ReviewStep, RunStep })
        {
            panel.HorizontalScrollBarVisibility = narrow ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            panel.HorizontalScrollMode = narrow ? ScrollMode.Auto : ScrollMode.Disabled;
        }
    }

    private void UpdateStatusSeverity()
    {
        string text = StatusText.Text;
        bool recorded = text.StartsWith("Recorded ", StringComparison.Ordinal);
        StatusBar.Severity = text.StartsWith("Blocked", StringComparison.Ordinal) || text.StartsWith("Could not", StringComparison.Ordinal)
                || text.Contains("could not continue", StringComparison.Ordinal)
                || recorded && (text.Contains(" Error", StringComparison.Ordinal) || text.Contains(" Interrupted", StringComparison.Ordinal))
                ? InfoBarSeverity.Error
            : text.Contains("ancel", StringComparison.Ordinal) || text.StartsWith("Approval declined", StringComparison.Ordinal)
                || recorded && text.Contains(" TimedOut", StringComparison.Ordinal)
                ? InfoBarSeverity.Warning
            : text.StartsWith("Saved", StringComparison.Ordinal) || text.StartsWith("Ready", StringComparison.Ordinal)
                ? InfoBarSeverity.Success
            : InfoBarSeverity.Informational;
    }

    private void DraftChanged(object sender, TextChangedEventArgs args) => _workflow?.DiscardReview();

    private void NumberDraftChanged(NumberBox sender, NumberBoxValueChangedEventArgs args) => _workflow?.DiscardReview();

    private void WithholdCheck_Click(object sender, RoutedEventArgs args) => _workflow?.DiscardReview();

    private void ConfigurationsChanged(object sender, SelectionChangedEventArgs args) => _workflow?.DiscardReview();

    private void OtherTasksChanged(object sender, SelectionChangedEventArgs args) => _workflow?.DiscardReview();

    private async void Discover_Click(object sender, RoutedEventArgs args)
    {
        if (_workflow is not { } workflow || _operation is not null)
        {
            return;
        }
        using var operation = new CancellationTokenSource();
        _operation = operation;
        SetDraftEnabled(false);
        CancelButton.IsEnabled = true;
        try
        {
            StatusText.Text = "Discovering Model strategies through the pinned SDK. No model request will be sent.";
            var strategies = await Task.Run(() => workflow.DiscoverStrategiesAsync(operation.Token));
            Strategies.ItemsSource = strategies.Select(strategy => new StrategyItem(strategy)).ToArray();
            StatusText.Text = $"{strategies.Count(strategy => strategy.Available)} of {strategies.Length} strategies are selectable. "
                + "Each unavailable strategy shows its reason.";
        }
        catch (ComparisonBlockedException exception)
        {
            StatusText.Text = $"Blocked: {exception.Message}";
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            StatusText.Text = "Discovery cancelled.";
        }
        catch (Exception exception)
        {
            StatusText.Text = $"Discovery could not continue ({exception.GetType().Name}).";
        }
        finally
        {
            _operation = null;
            SetDraftEnabled(true);
            CancelButton.IsEnabled = false;
            if (_closeRequested)
            {
                Close();
            }
        }
    }

    private const string ModelDefaultEffort = "Model default";

    /// <summary>Lists the controls the runtime adapter enforces, with their support level; the tool lists come from it.</summary>
    private void RefreshControls()
    {
        var controls = _workflow!.GetConfigurationControls();
        string[] tools = [.. controls.Select(control => control.Tool).OfType<string>()];
        VisibleTools.ItemsSource = tools;
        VisibleTools.SelectAll();
        DeniedTools.ItemsSource = tools;
        ReasoningEfforts.ItemsSource = new[] { ModelDefaultEffort };
        ReasoningEfforts.SelectedIndex = 0;
        AdvancedOptions.ItemsSource = ConfigurationText.AdvancedOptions(controls).Select(option => new AdvancedItem(option)).ToArray();
        ControlSupportText.Text = string.Join("\n", controls.Select(control => $"{control.Name}: {control.Support}. {control.Note}"));
        TaskNetworkModes.ItemsSource = ConfigurationText.NetworkModes(controls).Select(item => new ComboBoxItem
        {
            Content = item.Available ? item.Mode.ToString() : $"{item.Mode} (not enforceable here)",
            Tag = item.Mode,
            IsEnabled = item.Available
        }).ToArray();
        TaskNetworkModes.SelectedIndex = 0;
        _webToolsAvailable = ConfigurationText.IsVerified(controls, "Web tools");
        _mcpAvailable = ConfigurationText.IsVerified(controls, "Local MCP servers");
        WebToolsOption.IsEnabled = _webToolsAvailable;
        McpServers.IsEnabled = _mcpAvailable;
    }

    private bool _webToolsAvailable;
    private bool _mcpAvailable;

    private void Strategies_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        var efforts = Strategies.SelectedItem is StrategyItem { Availability.Available: true } choice
            ? choice.Availability.ReasoningEfforts : [];
        ReasoningEfforts.ItemsSource = new[] { ModelDefaultEffort }.Concat(efforts).ToArray();
        ReasoningEfforts.SelectedIndex = 0;
    }

    private void SaveConfiguration_Click(object sender, RoutedEventArgs args)
    {
        if (_workflow is not { } workflow || _operation is not null)
        {
            return;
        }
        if (Strategies.SelectedItem is not StrategyItem { Availability.Available: true } choice)
        {
            StatusText.Text = Strategies.SelectedItem is StrategyItem refused
                ? $"Blocked: {refused.Availability.Name} is unavailable. {refused.Availability.Reason}"
                : "Blocked: discover strategies and select an available one first.";
            return;
        }
        try
        {
            // Without runtime controls the tool lists are empty, so the runtime default tool set applies.
            var visible = VisibleTools.Items.Count == 0 ? default : VisibleTools.SelectedItems.OfType<string>().ToImmutableArray();
            var denied = DeniedTools.SelectedItems.OfType<string>().ToImmutableArray();
            string? effort = ReasoningEfforts.SelectedItem is string selected && selected != ModelDefaultEffort ? selected : null;
            var network = TaskNetworkModes.SelectedItem is ComboBoxItem { Tag: TaskNetworkMode mode } ? mode : TaskNetworkMode.Blocked;
            var advanced = AdvancedOptions.SelectedItems.OfType<AdvancedItem>().Select(item => item.Option).ToImmutableArray();
            var saved = workflow.SaveConfiguration(new(ConfigurationName.Text.Trim(), choice.Availability.Strategy, visible,
                denied.IsEmpty ? default : denied, effort, network, WebToolsOption.IsChecked == true,
                ConfigurationText.ParseMcpServers(McpServers.Text), advanced.IsEmpty ? null : new(advanced)));
            RefreshConfigurations(saved.Id);
            StatusText.Text = $"Saved Configuration {saved.Draft.Name}.";
        }
        catch (Exception exception) when (exception is ComparisonBlockedException or ArgumentException or KeyNotFoundException)
        {
            StatusText.Text = $"Blocked: {exception.Message}";
        }
        catch (Exception exception)
        {
            StatusText.Text = $"Could not save the Configuration ({exception.GetType().Name}).";
        }
    }

    private void RefreshConfigurations(Guid? added = null)
    {
        var selected = SavedConfigurations.SelectedItems.OfType<ConfigurationItem>().Select(item => item.Saved.Id).ToHashSet();
        if (added is Guid id)
        {
            selected.Add(id);
        }
        var items = _workflow!.GetSavedConfigurations().Select(saved => new ConfigurationItem(saved)).ToArray();
        SavedConfigurations.ItemsSource = items;
        foreach (var item in items.Where(item => selected.Contains(item.Saved.Id)))
        {
            SavedConfigurations.SelectedItems.Add(item);
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs args) => _operation?.Cancel();

    private async void Prepare_Click(object sender, RoutedEventArgs args)
    {
        if (_workflow is not { } workflow || _operation is not null)
        {
            return;
        }
        if (!TryReadLimit(CpuLimit.Text, out int? cpu) || !TryReadLimit(MemoryLimit.Text, out int? memory)
            || !TryReadNumber(ExecutionLimit, out int? executionMinutes) || executionMinutes is not int minutes)
        {
            StatusText.Text = "Blocked: enter limits as positive whole numbers. The execution limit is required.";
            return;
        }
        if (!TryReadNumber(Repetitions, out int? repeated) || repeated is not int repetitions)
        {
            StatusText.Text = "Blocked: enter the repetition count as a positive whole number.";
            return;
        }

        ImmutableArray<ConfigurationDraft> configurations =
            [.. SavedConfigurations.SelectedItems.OfType<ConfigurationItem>().Select(item => item.Saved.Draft)];
        if (configurations.IsEmpty)
        {
            StatusText.Text = "Blocked: select at least one saved Configuration to run.";
            return;
        }
        ImmutableArray<Guid> otherTasks = [.. OtherTasks.SelectedItems.OfType<TaskItem>().Select(item => item.Task.Id)];
        var draft = new ComparisonDraft(new(Repository.Text.Trim(), Commit.Text.Trim(), Prompt.Text, Packages.Text.Trim(),
            Setup.Text.ReplaceLineEndings("\n").Trim(), CheckCommand.Text.Trim(), ReadArguments(CheckArguments.Text),
            new(TimeSpan.FromMinutes(minutes), cpu, memory), WithholdCheck.IsChecked == true),
            configurations, Repetitions: repetitions, OtherTasks: otherTasks);
        Guid? taskId = _savedTaskId;
        var before = workflow.GetSavedTasks().ToDictionary(task => task.Id, task => task.PreparedAt);
        using var operation = new CancellationTokenSource();
        _operation = operation;
        SetDraftEnabled(false);
        CancelButton.IsEnabled = true;
        Guid? selected = null;
        try
        {
            StatusText.Text = "Preparing the Task and checking the protected baseline. No model request will be sent.";
            var comparison = await Task.Run(() => workflow.PrepareComparisonAsync(draft, taskId, operation.Token));
            operation.Token.ThrowIfCancellationRequested();
            selected = comparison.Id;
            await ReviewAndExecuteAsync(workflow, comparison, operation.Token);
        }
        catch (ComparisonBlockedException exception)
        {
            StatusText.Text = $"Blocked: {exception.Message}";
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            StatusText.Text = "Cancelled. Any retained evidence is shown below.";
        }
        catch (Exception exception)
        {
            StatusText.Text = $"Comparison could not continue ({exception.GetType().Name}). Check local history for retained evidence.";
        }
        finally
        {
            workflow.DiscardReview();
            _confirmation = null;
            _operation = null;
            SetDraftEnabled(true);
            CancelButton.IsEnabled = false;
            if (_closeRequested)
            {
                Close();
            }
            else
            {
                try
                {
                    RefreshHistory(selected);
                    // Reload the editor only from the edited Task this attempt saved; other selected Tasks and a refused
                    // or cancelled attempt keep the edits.
                    var saved = workflow.GetSavedTasks().FirstOrDefault(task => taskId is Guid edited
                        ? task.Id == edited && before.TryGetValue(task.Id, out var preparedAt) && preparedAt != task.PreparedAt
                        : !before.ContainsKey(task.Id));
                    RefreshTasks(saved?.Id ?? taskId, load: saved is not null);
                }
                catch (Exception exception)
                {
                    StatusText.Text = $"Could not refresh local history ({exception.GetType().Name}).";
                }
            }
        }
    }

    /// <summary>Shows the in-page review for a prepared Comparison and, once approved, runs it with a live event feed.</summary>
    private async Task ReviewAndExecuteAsync(ComparisonWorkflow workflow, Comparison comparison, CancellationToken token)
    {
        bool started = false;
        try
        {
            int runs = comparison.PlannedRunCount;
            StatusText.Text = "Ready for review. No Run has started.";
            ReviewHost.Children.Clear();
            ReviewHost.Children.Add(new TextBlock { Text = "Tasks", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
            ReviewHost.Children.Add(new TextBlock { Text = Describe(comparison), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            ReviewHost.Children.Add(new TextBlock { Text = "Effective Configurations", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
            ReviewHost.Children.Add(new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollMode = ScrollMode.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollMode = ScrollMode.Disabled,
                Content = SideBySide(comparison.Configurations)
            });
            foreach (var warning in comparison.LaunchWarnings)
            {
                ReviewHost.Children.Add(new InfoBar
                {
                    IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning, Title = "Warning", Message = warning.Message
                });
            }
            ReviewRunCount.Text = runs.ToString(System.Globalization.CultureInfo.CurrentCulture);
            ReviewRunTitle.Text = runs == 1 ? "potentially billable Run" : "potentially billable Runs";
            ReviewRunText.Text = $"{comparison.Tasks.Length} {(comparison.Tasks.Length == 1 ? "Task" : "Tasks")} × "
                + $"{comparison.Configurations.Length} {(comparison.Configurations.Length == 1 ? "Configuration" : "Configurations")} × "
                + $"{comparison.Repetitions} {(comparison.Repetitions == 1 ? "repetition" : "repetitions")} = "
                + $"{runs} potentially billable {(runs == 1 ? "Run" : "Runs")}, one after another. Every Run of a Task starts "
                + "fresh from that Task's prepared starting state; Configuration order rotates each repetition and failed "
                + "Runs are not retried. " + RunTelemetryPresentation.InvoiceWarning;
            ApproveText.Text = runs == 1 ? "Start one Run" : $"Start {runs} Runs";
            AutomationProperties.SetName(ApproveButton, runs == 1 ? "Approve and start one Run" : $"Approve and start {runs} Runs");
            ReviewPanel.Visibility = Visibility.Visible;
            ShowWizard(2);
            var approval = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _approval = approval;
            bool approved;
            using (token.Register(() => approval.TrySetResult(false)))
            {
                approved = await approval.Task;
            }
            _approval = null;
            ReviewPanel.Visibility = Visibility.Collapsed;
            if (!approved)
            {
                StatusText.Text = "Approval declined. No Run was started.";
                return;
            }
            token.ThrowIfCancellationRequested();
            started = true;
            ShowWizard(3);
            ViewResultsButton.IsEnabled = false;
            RunProgress.Visibility = Visibility.Visible;
            StatusText.Text = "Rechecking prerequisites, then starting the approved Runs one at a time.";
            LiveEvents.Text = "";
            var recent = new Queue<string>();
            var labels = new Dictionary<Guid, string>();
            var progress = new Progress<RunEvent>(item =>
            {
                if (!labels.TryGetValue(item.RunId, out var label))
                {
                    try
                    {
                        label = workflow.GetRuns(comparison.Id).FirstOrDefault(run => run.Id == item.RunId) is { } run
                            ? RunLabel(comparison, run) : null;
                    }
                    catch (Exception)
                    {
                        // Displaying an event must never interrupt the Comparison.
                    }
                    labels[item.RunId] = label ??= $"Run {item.Sequence + 1}";
                }
                recent.Enqueue($"{item.Time.ToLocalTime():HH:mm:ss} {label ?? "Run"}: {Describe(item)}");
                while (recent.Count > 12)
                {
                    recent.Dequeue();
                }
                LiveEvents.Text = string.Join("\n", recent);
            });
            CancelRunButton.IsEnabled = true;
            await Task.Run(() => workflow.ExecuteAsync(comparison.Id, confirmedRunCount: runs, token, progress));
            StatusText.Text = $"{Outcomes(workflow.GetRuns(comparison.Id))}. See each Run's separate outcome below.";
        }
        finally
        {
            CancelRunButton.IsEnabled = false;
            RunProgress.Visibility = Visibility.Collapsed;
            ReviewPanel.Visibility = Visibility.Collapsed;
            _approval = null;
            ViewResultsButton.IsEnabled = started;
        }
    }

    private async void EventRun_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        var selection = EventRun.SelectedItem as RunChoice;
        ReviewNote.Text = selection?.Note ?? "";
        SaveReviewButton.IsEnabled = ReviewNote.IsEnabled = selection?.CanReview == true;
        ReviewStatus.Text = "";
        RunDetails.Text = "";
        RunEvents.Text = "Not available.";
        SetDiff("Not available.");
        DiffCaption.Text = "Code diff and agent response for the Run selected on the Runs tab. Untrusted text.";
        if (_workflow is not { } workflow || EventRun.SelectedItem is not RunChoice choice)
        {
            return;
        }
        var run = choice.Run;
        RunDetails.Text = $"{choice}: {run.Outcome}\nRequested strategy: {Strategy(run.RequestedStrategy)}" +
            $"\nReported models: {Models(run.Models)}\nAgent outcome: {Display(run.AgentOutcome)}" +
            $"\nCleanup: {Display(run.Cleanup)}\nCandidate snapshot: {Display(run.CandidateIdentity)}\n{run.Diagnostic}\n" +
            (run.Evaluation?.DescribeChecks() ?? "Evaluation: Not available.\nCorrectness: Not available.") +
            "\n" + RunTelemetryPresentation.Describe(run);
        RunEvents.Text = "Loading...";
        SetDiff("Loading...");
        string eventsText;
        string diffText;
        string? responseText = null;
        try
        {
            var (events, artifacts) = await Task.Run(() => (workflow.GetEvents(choice.Id), workflow.GetArtifacts(choice.Id)));
            eventsText = events.IsEmpty ? "Not recorded."
                : string.Join("\n", events.Select(item => $"{item.Time.ToLocalTime():HH:mm:ss} {Describe(item)}"));
            diffText = artifacts.CodePatch switch { null => "Not available.", "" => "No code changes.", _ => Preview(artifacts.CodePatch) };
            if (artifacts.Transcript is { } transcript)
            {
                responseText = Preview(transcript);
            }
        }
        catch (Exception exception)
        {
            eventsText = diffText = $"Could not read the Run's evidence ({exception.GetType().Name}).";
        }
        if (!_closeRequested && EventRun.SelectedItem == choice)
        {
            RunEvents.Text = eventsText;
            SetDiff(diffText, responseText);
            DiffCaption.Text = $"{choice}. Code diff and agent response; untrusted text.";
        }

        static string Preview(string text) => text.Length <= 32_000 ? text
            : text[..(char.IsHighSurrogate(text[31_999]) ? 31_999 : 32_000)] + "\n[Preview truncated; export for the full evidence.]";
    }

    private void SaveReview_Click(object sender, RoutedEventArgs args)
    {
        if (_workflow is not { } workflow || EventRun.SelectedItem is not RunChoice { CanReview: true } choice)
        {
            return;
        }
        string? note = string.IsNullOrWhiteSpace(ReviewNote.Text) ? null : ReviewNote.Text;
        try
        {
            workflow.SetHumanReview(choice.Id, note);
            choice.Note = note;
            ReviewNote.Text = note ?? "";
            ReviewStatus.Text = note is null ? "Human review cleared." : "Human review saved.";
        }
        catch (UnsafeDraftException exception)
        {
            ReviewStatus.Text = exception.Message;
        }
        catch (Exception exception)
        {
            ReviewStatus.Text = $"Could not save the human review ({exception.GetType().Name}).";
        }
    }

    private sealed class RunChoice(Run run, string label)
    {
        public Run Run { get; } = run;
        public Guid Id { get; } = run.Id;
        public bool CanReview { get; } = run.Outcome != RunOutcome.InProgress;
        public string? Note { get; set; } = run.HumanReview;
        public override string ToString() => label;
    }

    private void CancelRun_Click(object sender, RoutedEventArgs args)
    {
        if (_workflow?.CancelCurrentRun() == true)
        {
            StatusText.Text = "Cancelling the current Run. Later Runs continue only after its cleanup is verified.";
        }
        else
        {
            StatusText.Text = "No Run is active right now (prerequisites are being checked or the next Run is starting). " +
                "Use \"Stop Comparison\" to end the whole Comparison.";
        }
    }

    private async void Rerun_Click(object sender, RoutedEventArgs args)
    {
        if (_workflow is not { } workflow || _operation is not null || History.SelectedItem is not HistoryRow item)
        {
            return;
        }
        using var operation = new CancellationTokenSource();
        _operation = operation;
        SetDraftEnabled(false);
        CancelButton.IsEnabled = true;
        Guid? selected = item.Comparison.Id;
        try
        {
            StatusText.Text = "Preparing a rerun from the saved Tasks and Configurations. No model request will be sent.";
            var comparison = await Task.Run(() => workflow.PrepareRerunAsync(item.Comparison.Id, operation.Token));
            operation.Token.ThrowIfCancellationRequested();
            selected = comparison.Id;
            await ReviewAndExecuteAsync(workflow, comparison, operation.Token);
        }
        catch (ComparisonBlockedException exception)
        {
            StatusText.Text = $"Blocked: {exception.Message}";
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            StatusText.Text = "Cancelled. Any retained evidence is shown below.";
        }
        catch (Exception exception)
        {
            StatusText.Text = $"Rerun could not continue ({exception.GetType().Name}). Check local history for retained evidence.";
        }
        finally
        {
            workflow.DiscardReview();
            _confirmation = null;
            _operation = null;
            SetDraftEnabled(true);
            CancelButton.IsEnabled = false;
            if (_closeRequested)
            {
                Close();
            }
            else
            {
                try
                {
                    RefreshHistory(selected);
                }
                catch (Exception exception)
                {
                    StatusText.Text = $"Could not refresh local history ({exception.GetType().Name}).";
                }
            }
        }
    }

    private static string Describe(RunEvent item) => item.Name is null ? item.Kind.ToString() : $"{item.Kind} {item.Name}";

    private void SetDraftEnabled(bool enabled)
    {
        Control[] inputs =
        [
            Repository, Commit, Prompt, Packages, Setup, CheckCommand, CheckArguments, CpuLimit, MemoryLimit, ExecutionLimit,
            WithholdCheck, PrepareButton, DiscoverButton, SaveConfigurationButton, Strategies, ConfigurationName, VisibleTools,
            DeniedTools, ReasoningEfforts, AdvancedOptions, TaskNetworkModes, SavedConfigurations, SavedTasks, OtherTasks,
            Repetitions, NewTaskButton, RerunButton
        ];
        foreach (var input in inputs)
        {
            input.IsEnabled = enabled;
        }
        WebToolsOption.IsEnabled = enabled && _webToolsAvailable;
        McpServers.IsEnabled = enabled && _mcpAvailable;
        BusyRing.IsActive = !enabled;
        BusyRing.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshTasks(Guid? selected, bool load)
    {
        var items = _workflow!.GetSavedTasks().Select(task => new TaskItem(task)).ToArray();
        var kept = OtherTasks.SelectedItems.OfType<TaskItem>().Select(item => item.Task.Id).ToHashSet();
        _refreshingTasks = true;
        try
        {
            SavedTasks.ItemsSource = items;
            SavedTasks.SelectedItem = items.FirstOrDefault(item => item.Task.Id == selected);
            OtherTasks.ItemsSource = items;
            foreach (var included in items.Where(task => kept.Contains(task.Task.Id)))
            {
                OtherTasks.SelectedItems.Add(included);
            }
        }
        finally
        {
            _refreshingTasks = false;
        }
        if (load && SavedTasks.SelectedItem is TaskItem item)
        {
            LoadTask(item.Task);
        }
    }

    private void SavedTaskChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_refreshingTasks && SavedTasks.SelectedItem is TaskItem item)
        {
            LoadTask(item.Task);
        }
    }

    private void LoadTask(SavedTask task)
    {
        _savedTaskId = task.Id;
        var draft = task.Draft;
        Repository.Text = draft.RepositoryPath;
        Commit.Text = draft.Commit;
        Prompt.Text = draft.Prompt;
        Packages.Text = draft.Packages;
        Setup.Text = draft.SetupCommand;
        CheckCommand.Text = draft.AcceptanceCommand;
        CheckArguments.Text = draft.AcceptanceArguments.IsDefaultOrEmpty ? "" : string.Join('\n', draft.AcceptanceArguments);
        WithholdCheck.IsChecked = draft.WithholdCheck;
        CpuLimit.Text = draft.Limits.CpuCount?.ToString() ?? "";
        MemoryLimit.Text = draft.Limits.MemoryMiB?.ToString() ?? "";
        ExecutionLimit.Value = draft.Limits.RunTimeout.TotalMinutes;
        var preparation = task.Preparation;
        PreparationText.Text = $"Preparation ({task.PreparedAt.ToLocalTime():g}): {preparation.Status}" +
            $"\nResolved commit: {Display(preparation.StartingCommit)}\nImage digest: {Display(preparation.Environment)}" +
            $"\nPrepared starting state: {Display(preparation.PreparedState)}" +
            $"\nSetup exit status: {(draft.SetupCommand.Length == 0 ? "No setup" : Display(preparation.SetupExitCode))}" +
            $"\nBaseline check: {preparation.BaselineExitCode switch { null => "Could not run", 0 => "Passed (exit 0)", int code => $"Failed (exit {code})" }}" +
            (preparation.Diagnostic is { } diagnostic ? $"\n{diagnostic}" : "");
    }

    private void NewTask_Click(object sender, RoutedEventArgs args)
    {
        _savedTaskId = null;
        SavedTasks.SelectedItem = null;
        PreparationText.Text = "New Task. Not prepared.";
    }

    private static bool TryReadLimit(string text, out int? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }
        if (int.TryParse(text.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
            out int parsed) && parsed > 0)
        {
            value = parsed;
            return true;
        }
        return false;
    }

    private static bool TryReadNumber(NumberBox box, out int? value)
    {
        value = null;
        if (double.IsNaN(box.Value))
        {
            return true;
        }
        if (box.Value >= 1 && box.Value <= int.MaxValue && Math.Floor(box.Value) == box.Value)
        {
            value = (int)box.Value;
            return true;
        }
        return false;
    }

    private void RefreshHistory(Guid? selected = null)
    {
        var workflow = _workflow!;
        int count = workflow.QuarantinedHistoryRows;
        HistoryStatus.Text = (count != 0
            ? $"{count} unreadable history records were quarantined. " : "") +
            (workflow.HasPendingArtifactDeletions ? "Some artifact deletions are pending; the app retries on restart." : "");
        selected ??= (History.SelectedItem as HistoryRow)?.Comparison.Id;
        _historyRows = [.. workflow.GetComparisons().Select(comparison => new HistoryRow(comparison))];
        ApplyHistoryFilter(selected, fallbackToFirst: true, reload: true);
    }

    private void ApplyHistoryFilter(Guid? selected, bool fallbackToFirst, bool reload)
    {
        object? previous = History.SelectedItem;
        var kept = ComparisonDashboard.FilterHistory([.. _historyRows.Select(row => row.Comparison)], HistoryFilter.Text, selected);
        var rowsById = _historyRows.ToDictionary(row => row.Comparison.Id);
        HistoryRow[] rows = [.. kept.Select(comparison => rowsById[comparison.Id])];
        _refreshingHistory = true;
        try
        {
            History.ItemsSource = rows;
            History.SelectedItem = rows.FirstOrDefault(row => row.Comparison.Id == selected)
                ?? (fallbackToFirst ? rows.FirstOrDefault() : null);
        }
        finally
        {
            _refreshingHistory = false;
        }
        HistoryEmpty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryEmpty.Text = _historyRows.Length == 0 ? "No Comparisons yet. Start one with New Comparison." : "No Comparison matches the filter.";
        // Filtering keeps the open Comparison listed; reloading it would discard the selected Run and an unsaved review note.
        if (reload || !ReferenceEquals(previous, History.SelectedItem))
        {
            LoadComparison();
        }
    }

    private void HistoryFilter_TextChanged(object sender, TextChangedEventArgs args) =>
        ApplyHistoryFilter((History.SelectedItem as HistoryRow)?.Comparison.Id, fallbackToFirst: false, reload: false);

    private void HistoryChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_refreshingHistory)
        {
            return;
        }
        LoadComparison();
        if (History.SelectedItem is not null)
        {
            ShowDetail();
        }
    }

    // Selecting an already selected row raises no SelectionChanged, so a click on it must still open its results.
    private void History_ItemClick(object sender, ItemClickEventArgs args)
    {
        if (ReferenceEquals(args.ClickedItem, History.SelectedItem))
        {
            ShowDetail();
        }
    }

    private async void LoadComparison()
    {
        SetDiff("Not available.");
        EventRun.ItemsSource = null;
        RunEvents.Text = "Not available.";
        ResultText.Text = "";
        SummaryText.Text = "";
        ClearDashboard();
        bool selected = History.SelectedItem is HistoryRow;
        RerunButton.IsEnabled = selected && _operation is null;
        ExportButton.IsEnabled = DeleteButton.IsEnabled = selected;
        if (_workflow is not { } workflow || History.SelectedItem is not HistoryRow item)
        {
            DetailTitle.Text = "No Comparison selected";
            DetailCaption.Text = "";
            return;
        }

        var comparison = item.Comparison;
        DetailTitle.Text = item.Title;
        DetailCaption.Text = $"Comparison · {HistoryRow.Plural(comparison.Tasks.Length, "Task")} × "
            + $"{HistoryRow.Plural(comparison.Configurations.Length, "Configuration")} × "
            + $"{HistoryRow.Plural(comparison.Repetitions, "repetition")} · {comparison.Id}";
        try
        {
            var text = new StringBuilder(Describe(comparison)).Append('\n').Append(Settings(comparison.Configurations));
            var runs = await Task.Run(() => workflow.GetRuns(comparison.Id));
            if (_closeRequested || !ReferenceEquals(History.SelectedItem, item))
            {
                return;
            }
            SummaryText.Text = ComparisonSummary.Describe(comparison, runs);
            BuildDashboard(comparison, runs);
            if (runs.Length == 0)
            {
                text.Append("\nNo Run was started.");
            }
            else
            {
                var choices = runs.Select(run => new RunChoice(run, RunLabel(comparison, run))).ToArray();
                EventRun.ItemsSource = choices;
                EventRun.SelectedItem = choices[0];
            }
            ResultText.Text = text.ToString();
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(History.SelectedItem, item) && !_closeRequested)
            {
                ResultText.Text = $"Could not read retained evidence ({exception.GetType().Name}).";
                SummaryText.Text = ResultText.Text;
            }
        }
    }

    private void ClearDashboard()
    {
        Matrix.Children.Clear();
        Matrix.RowDefinitions.Clear();
        Matrix.ColumnDefinitions.Clear();
        foreach (var value in new[] { KpiRuns, KpiCorrect, KpiTime, KpiTokens })
        {
            value.Text = "—";
        }
        foreach (var caption in new[] { KpiRunsDetail, KpiCorrectDetail, KpiTimeDetail, KpiTokensDetail })
        {
            caption.Text = "";
        }
    }

    /// <summary>Fills the headline cards and the Task × Configuration grid; every value comes from the recorded Runs.</summary>
    private void BuildDashboard(Comparison comparison, ImmutableArray<Run> runs)
    {
        // Overlapping loads of the same row can both reach this point, so always rebuild from empty.
        ClearDashboard();
        var terminal = runs.Where(run => run.Outcome != RunOutcome.InProgress).ToArray();
        KpiRuns.Text = $"{terminal.Length} / {comparison.PlannedRunCount}";
        KpiRunsDetail.Text = runs.Length == 0 ? "No Run was started" : Outcomes(runs);

        var headlines = ComparisonDashboard.Headlines(comparison, runs);
        KpiCorrect.Text = headlines.MostCorrect is { } best ? $"{best.Stats.Passed} / {best.Stats.Evaluated}" : "Not available";
        KpiCorrectDetail.Text = headlines.MostCorrect?.ConfigurationId ?? "No Run has a Correctness verdict";
        KpiTime.Text = RunTelemetryPresentation.Duration(headlines.Fastest?.Stats.MedianAgentTime);
        KpiTimeDetail.Text = headlines.Fastest?.ConfigurationId ?? "No agent time was measured";
        KpiTokens.Text = headlines.Leanest?.Stats.MedianTokens is decimal tokens ? ComparisonDashboard.CompactTokens(tokens) : "Not available";
        KpiTokensDetail.Text = headlines.Leanest is { } leanest ? $"{leanest.ConfigurationId}; input + output, partial reports included"
            : "No token usage was reported";

        // Header row, then one row per Task and Configuration.
        string[] headers = ["Configuration", "Repetitions", "Correct", "Median agent time", "Median tokens"];
        foreach (var _ in headers)
        {
            Matrix.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        }
        Matrix.RowDefinitions.Add(new() { Height = GridLength.Auto });
        for (int column = 0; column < headers.Length; column++)
        {
            Place(new TextBlock
            {
                Text = headers[column], Margin = new(0, 8, 0, 8),
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            }, 0, column);
        }
        int row = 1;
        foreach (var task in comparison.Tasks)
        {
            foreach (var config in comparison.Configurations)
            {
                var group = runs.Where(run => run.TaskId == task.Id && run.ConfigurationId == config.Id).ToArray();
                var stats = ComparisonDashboard.Stats(group);
                Matrix.RowDefinitions.Add(new() { Height = GridLength.Auto });
                var label = new StackPanel { Margin = new(0, 10, 0, 10), VerticalAlignment = VerticalAlignment.Center };
                label.Children.Add(new TextBlock { Text = config.Id, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
                label.Children.Add(new TextBlock
                {
                    Text = comparison.Tasks.Length > 1 ? $"{TaskLabel(comparison, task.Id)} · {Strategy(config.Strategy)}" : Strategy(config.Strategy),
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                });
                Place(label, row, 0);

                var cells = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                for (int repetition = 0; repetition < comparison.Repetitions; repetition++)
                {
                    cells.Children.Add(Cell(comparison, group.FirstOrDefault(run => run.Repetition == repetition), repetition,
                        $"{TaskLabel(comparison, task.Id)}, Configuration {config.Id}"));
                }
                Place(cells, row, 1);

                Place(Value(stats.Evaluated == 0 ? "Not available" : $"{stats.Passed} / {stats.Evaluated}"), row, 2);
                Place(Value(RunTelemetryPresentation.Duration(stats.MedianAgentTime)), row, 3);
                Place(Value(stats.MedianTokens is decimal median ? ComparisonDashboard.CompactTokens(median) : "Not available"), row, 4);
                row++;
            }
        }

        static TextBlock Value(string text) => new() { Text = text, VerticalAlignment = VerticalAlignment.Center };

        void Place(FrameworkElement element, int r, int c)
        {
            Grid.SetRow(element, r);
            Grid.SetColumn(element, c);
            Matrix.Children.Add(element);
        }
    }

    private Button Cell(Comparison comparison, Run? run, int repetition, string group)
    {
        (string kind, string glyph, string description) = run switch
        {
            null => ("Neutral", "\uE738", "no Run record"),
            { Outcome: RunOutcome.InProgress } => ("Neutral", "\uE916", "in progress"),
            { Evaluation.Correctness: Correctness.Passed } => ("Passed", "\uE73E", $"{run.Outcome}, Correctness passed"),
            { Evaluation.Correctness: Correctness.Failed } => ("Failed", "\uE711", $"{run.Outcome}, Correctness failed"),
            { Outcome: RunOutcome.TimedOut } => ("Warning", "\uE823", "TimedOut, no Correctness verdict"),
            _ => ("Neutral", "\uE738", $"{run.Outcome}, no Correctness verdict")
        };
        string name = $"{group}, repetition {repetition + 1}: {description}";
        var button = new Button
        {
            Padding = new(0), BorderThickness = new(0), Background = null, IsEnabled = run is not null,
            Content = new Border
            {
                Style = (Style)Application.Current.Resources[$"RunCell{kind}Style"],
                Child = new FontIcon { Glyph = glyph, Style = (Style)Application.Current.Resources[$"RunGlyph{kind}Style"] }
            }
        };
        ToolTipService.SetToolTip(button, run is null ? name : $"{name}. Select to inspect {RunLabel(comparison, run)}.");
        AutomationProperties.SetName(button, name);
        if (run is not null)
        {
            button.Click += (_, _) =>
            {
                EventRun.SelectedItem = (EventRun.ItemsSource as RunChoice[])?.FirstOrDefault(choice => choice.Id == run.Id);
                DetailTabs.SelectedItem = DetailTabs.Items[1];
            };
        }
        return button;
    }

    private void SetDiff(string patch, string? agentResponse = null)
    {
        _diffText = agentResponse is null ? patch : $"{patch}\n{ComparisonDashboard.AgentResponseMarker}\n{agentResponse}";
        Diff.ItemsSource = DiffLine.Parse(patch, agentResponse);
        CopyStatus.Text = "";
        CopyStatus.Visibility = Visibility.Collapsed;
    }

    private void CopyDiff_Click(object sender, RoutedEventArgs args)
    {
        var package = new DataPackage();
        package.SetText(_diffText);
        bool copied;
        try
        {
            // Run evidence is sensitive, untrusted text: keep it out of clipboard history and cross-device sync.
            copied = Clipboard.SetContentWithOptions(package, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false });
        }
        catch (Exception)
        {
            copied = false;
        }
        // Another app can hold the clipboard open; the previous contents then stay in place.
        CopyStatus.Text = copied ? "" : "Could not copy. The clipboard may be in use; try again.";
        CopyStatus.Visibility = copied ? Visibility.Collapsed : Visibility.Visible;
        if (!copied)
        {
            // The text is identical on repeated failures, so announce each one explicitly.
            FrameworkElementAutomationPeer.CreatePeerForElement(CopyStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    private void DetailTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (SummaryPanel is null)
        {
            return;
        }
        string tab = (sender.SelectedItem?.Tag as string) ?? "Summary";
        SummaryPanel.Visibility = tab == "Summary" ? Visibility.Visible : Visibility.Collapsed;
        RunsPanel.Visibility = tab == "Runs" ? Visibility.Visible : Visibility.Collapsed;
        DiffPanel.Visibility = tab == "Diff" ? Visibility.Visible : Visibility.Collapsed;
        EvidencePanel.Visibility = tab == "Evidence" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowDetail()
    {
        DetailView.Visibility = Visibility.Visible;
        WizardView.Visibility = Visibility.Collapsed;
    }

    private void ShowWizard(int step)
    {
        DetailView.Visibility = Visibility.Collapsed;
        WizardView.Visibility = Visibility.Visible;
        WizardSteps.SelectedItem = WizardSteps.Items[step];
        UpdateWizard();
    }

    private int CurrentStep => WizardSteps.SelectedItem is { Tag: string tag } ? int.Parse(tag, System.Globalization.CultureInfo.InvariantCulture) : 0;

    private void WizardSteps_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) => UpdateWizard();

    private void UpdateWizard()
    {
        if (TaskStep is null)
        {
            return;
        }
        int step = CurrentStep;
        TaskStep.Visibility = step == 0 ? Visibility.Visible : Visibility.Collapsed;
        ConfigurationStep.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        ReviewStep.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        RunStep.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = step == 0 ? Visibility.Collapsed : Visibility.Visible;
        NextButton.Visibility = step < 2 ? Visibility.Visible : Visibility.Collapsed;
        StepCaption.Text = $"Step {step + 1} of 4";
    }

    private void Back_Click(object sender, RoutedEventArgs args) => ShowWizard(Math.Max(0, CurrentStep - 1));

    private void Next_Click(object sender, RoutedEventArgs args) => ShowWizard(Math.Min(3, CurrentStep + 1));

    private void NewComparison_Click(object sender, RoutedEventArgs args)
    {
        _refreshingHistory = true;
        try
        {
            History.SelectedItem = null;
        }
        finally
        {
            _refreshingHistory = false;
        }
        LoadComparison();
        int step = _approval is not null ? 2 : _operation is not null && CancelRunButton.IsEnabled ? 3 : 0;
        if (step == 0)
        {
            // A fresh wizard must not show the previous Comparison's Run step.
            LiveEvents.Text = "";
            ViewResultsButton.IsEnabled = false;
        }
        ShowWizard(step);
    }

    private void ViewResults_Click(object sender, RoutedEventArgs args)
    {
        if (History.SelectedItem is not null)
        {
            ShowDetail();
        }
    }

    private void Approve_Click(object sender, RoutedEventArgs args) => _approval?.TrySetResult(true);

    private void Decline_Click(object sender, RoutedEventArgs args) => _approval?.TrySetResult(false);

    private async void ExportEvidence_Click(object sender, RoutedEventArgs args) => await ManageHistoryAsync(export: true);

    private async void DeleteHistory_Click(object sender, RoutedEventArgs args) => await ManageHistoryAsync(export: false);

    private async Task ManageHistoryAsync(bool export)
    {
        if (_workflow is not { } workflow || _operation is not null || History.SelectedItem is not HistoryRow item)
        {
            return;
        }

        using var operation = new CancellationTokenSource();
        _operation = operation;
        try
        {
            _confirmation = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = export ? "Export local Run evidence" : "Delete selected Comparison?",
                Content = export ? RunEvidenceExport.SensitivityWarning
                    : "This removes the saved Comparison and its owned Run evidence. Source repositories, saved Tasks, and other Comparisons are kept.",
                PrimaryButtonText = export ? "Choose folder" : "Delete",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };
            var confirmed = await _confirmation.ShowAsync();
            _confirmation = null;
            if (confirmed != ContentDialogResult.Primary || operation.IsCancellationRequested)
            {
                return;
            }
            if (export)
            {
                var picker = new Windows.Storage.Pickers.FolderPicker();
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                var folder = await picker.PickSingleFolderAsync();
                if (folder is null || operation.IsCancellationRequested)
                {
                    return;
                }
                string destination = Path.Combine(folder.Path, $"comparison-{item.Comparison.Id:N}-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}.zip");
                HistoryStatus.Text = "Exporting local evidence...";
                CancelExportButton.IsEnabled = true;
                // Keep the dashboard, and its Cancel export button, visible until the export ends.
                NewComparisonButton.IsEnabled = false;
                bool changed = await Task.Run(() =>
                    workflow.ExportRunEvidence(item.Comparison.Id, destination, [], operation.Token));
                HistoryStatus.Text = $"Saved evidence to {destination}." +
                    (changed ? " Redaction changed one or more patches; they may not apply." : "");
            }
            else
            {
                await Task.Run(() => workflow.DeleteComparison(item.Comparison.Id));
                if (!_closeRequested)
                {
                    RefreshHistory();
                    HistoryStatus.Text = "Deleted the selected Comparison and its owned evidence. " + HistoryStatus.Text;
                }
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            HistoryStatus.Text = "Export cancelled.";
        }
        catch (Exception exception)
        {
            string detail = "";
            if (!export && !_closeRequested)
            {
                try
                {
                    RefreshHistory();
                    detail = HistoryStatus.Text;
                }
                catch (Exception refreshError)
                {
                    detail = $"History could not be refreshed ({refreshError.GetType().Name}).";
                }
            }
            HistoryStatus.Text = $"Could not finish {(export ? "exporting evidence" : "deleting history")} ({exception.GetType().Name}). "
                + detail;
        }
        finally
        {
            CancelExportButton.IsEnabled = false;
            NewComparisonButton.IsEnabled = true;
            _confirmation = null;
            _operation = null;
            RerunButton.IsEnabled = History.SelectedItem is HistoryRow;
            if (_closeRequested)
            {
                Close();
            }
        }
    }

    private static string Describe(Comparison comparison) => string.Join("\n\n", comparison.Tasks.Select((task, index) =>
    {
        var command = task.Checks.FirstOrDefault();
        string arguments = command is not null && !command.Arguments.IsDefaultOrEmpty
            ? System.Text.Json.JsonSerializer.Serialize(command.Arguments) : "[]";
        return $"{TaskLabel(comparison, task.Id)} ({task.Id})" +
            $"\nRepository: {Display(task.RepositoryPath)}\nCommit: {task.StartingCommit}\nTask image: {task.PreparedEnvironment}" +
            $"\nAgent image: {Display(task.AgentEnvironment)}\nSetup: {(string.IsNullOrEmpty(task.SetupCommand) ? "None" : task.SetupCommand)}" +
            $"\nPrepared starting state: {Display(task.PreparedState)}" +
            $"\nAcceptance command{(command?.Withheld == true ? " (withheld)" : "")}: {command?.Command} {arguments}" +
            $"\nRun limit: {RunTelemetryPresentation.Duration(task.RunTimeout)}" +
            $"\nEvaluation limit: {RunTelemetryPresentation.Duration(task.EvaluationTimeout)}\nPrompt: {task.Prompt}";
    })) + $"\n\nRepetitions per Task and Configuration: {comparison.Repetitions}; planned Runs: {comparison.PlannedRunCount}";

    private static string TaskLabel(Comparison comparison, string taskId) =>
        $"Task {comparison.Tasks.Select(task => task.Id).ToList().IndexOf(taskId) + 1} of {comparison.Tasks.Length}";

    private static string RunLabel(Comparison comparison, Run run) =>
        $"Run {run.Sequence + 1} of {comparison.PlannedRunCount} ({TaskLabel(comparison, run.TaskId)}, " +
        $"repetition {run.Repetition + 1} of {comparison.Repetitions}, {run.ConfigurationId})";

    private static string Outcomes(IEnumerable<Run> runs) => "Recorded " + string.Join(", ",
        runs.GroupBy(run => run.Outcome).OrderBy(group => group.Key).Select(group => $"{group.Count()} {group.Key}"));

    private static string Settings(IEnumerable<Configuration> configurations) => string.Join("\n", configurations.Select(config =>
        $"Configuration {config.Id}: {Strategy(config.Strategy)}; tools {ToolList(config.Tools, ", ")}; " +
        $"permissions {string.Join(", ", config.Permissions)}; denied tools {Denied(config)}; reasoning effort {Effort(config)}; " +
        $"Task network {ConfigurationText.Network(config)}; web tools {ConfigurationText.Web(config)}; " +
        $"MCP servers {ConfigurationText.Mcp(config).ReplaceLineEndings("; ")}; " +
        $"advanced SDK controls {ConfigurationText.Advanced(config)}"));

    private static string ToolList(ImmutableArray<string> tools, string separator) =>
        tools.IsDefaultOrEmpty ? "none" : string.Join(separator, tools);

    private static string Denied(Configuration config) => ToolList(config.DeniedTools, ", ");

    private static string Effort(Configuration config) => config.ReasoningEffort ?? ModelDefaultEffort;

    /// <summary>Effective settings in one column per Configuration, so differences read across a row.</summary>
    private static Grid SideBySide(ImmutableArray<Configuration> configurations)
    {
        var grid = new Grid { ColumnSpacing = 16, RowSpacing = 4 };
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        (string Label, Func<Configuration, string> Value)[] rows =
        [
            ("Configuration", config => config.Id),
            ("Strategy", config => Strategy(config.Strategy)),
            ("Visible tools", config => ToolList(config.Tools, "\n")),
            ("Permissions", config => string.Join("\n", config.Permissions)),
            ("Denied tools", Denied),
            ("Reasoning effort", Effort),
            ("Task network", ConfigurationText.Network),
            ("Web tools", ConfigurationText.Web),
            ("MCP servers", ConfigurationText.Mcp),
            ("Advanced SDK controls", ConfigurationText.Advanced)
        ];
        foreach (var _ in configurations)
        {
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(220) });
        }
        for (int row = 0; row < rows.Length; row++)
        {
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Place(new TextBlock { Text = rows[row].Label, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }, row, 0);
            for (int column = 0; column < configurations.Length; column++)
            {
                Place(new TextBlock { Text = rows[row].Value(configurations[column]), TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true }, row, column + 1);
            }
        }
        return grid;

        void Place(FrameworkElement element, int row, int column)
        {
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            grid.Children.Add(element);
        }
    }

    private static string Strategy(ModelStrategy? strategy) => strategy switch
    {
        null => "Not available.",
        { Kind: ModelStrategyKind.Fixed } => $"Fixed {strategy.ModelId}",
        _ => strategy.Kind.ToString()
    };

    private static string Models(ModelAttribution? models) => models is null ? "Not recorded."
        : models.ModelIds.IsDefaultOrEmpty ? "unknown (not disclosed)"
        : $"{string.Join(", ", models.ModelIds)} ({models.Completeness})";

    private static string Display(object? value) => value?.ToString() ?? "Not available.";

    private static ImmutableArray<string> ReadArguments(string text) => text.Length == 0 ? [] : [.. text.ReplaceLineEndings("\n").Split('\n')];

    private sealed record TaskItem(SavedTask Task)
    {
        public string Label => $"{Task.Preparation.Status} | {Task.Draft.Prompt.ReplaceLineEndings(" ")[..Math.Min(40, Task.Draft.Prompt.ReplaceLineEndings(" ").Length)]} | {Task.Id}";
    }

    private sealed record StrategyItem(StrategyAvailability Availability)
    {
        public string Label => Availability.Available
            ? $"{Availability.Name} | {Strategy(Availability.Strategy)}"
            : $"Unavailable: {Availability.Name} | {Availability.Reason}";
    }

    private sealed record ConfigurationItem(SavedConfiguration Saved)
    {
        public string Label => $"{Saved.Draft.Name} | {Strategy(Saved.Draft.Strategy)}"
            + (Saved.Draft.AvailableTools.IsDefault ? "" : $" | tools {(Saved.Draft.AvailableTools.IsEmpty ? "none" : string.Join(", ", Saved.Draft.AvailableTools))}")
            + (Saved.Draft.DeniedTools.IsDefaultOrEmpty ? "" : $" | denied {string.Join(", ", Saved.Draft.DeniedTools)}")
            + (Saved.Draft.ReasoningEffort is { } effort ? $" | effort {effort}" : "")
            + (Saved.Draft.TaskNetwork != TaskNetworkMode.Blocked ? $" | network {Saved.Draft.TaskNetwork}" : "")
            + (Saved.Draft.WebTools ? " | web tools" : "")
            + (Saved.Draft.McpServers.IsDefaultOrEmpty ? "" : $" | MCP {string.Join(", ", Saved.Draft.McpServers.Select(server => server.Name))}")
            + (Saved.Draft.Advanced?.Options is { IsDefaultOrEmpty: false } options
                ? $" | {string.Join(", ", options.Select(ConfigurationText.Describe))}" : "");
    }

    private sealed record AdvancedItem(AdvancedSdkOption Option)
    {
        public override string ToString() => ConfigurationText.Describe(Option);
    }

}
