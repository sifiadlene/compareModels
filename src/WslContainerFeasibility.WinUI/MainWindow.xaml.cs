using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace WslContainerFeasibility.WinUI;

/// <summary>Provides prerequisite checks, controlled fixture execution, and protected Evaluation.</summary>
public sealed partial class MainWindow : Window
{
    private readonly WslFixtureRunner _runner = new();
    private readonly WslProtectedEvaluationRunner _evaluationRunner = new();
    private CancellationTokenSource? _cancellation;
    private Task<FixtureRunResult>? _runTask;
    private Task<EvaluationRunResult>? _evaluationTask;
    private bool _waitingForClose;
    private bool _closeReady;

    /// <summary>Initializes the feasibility window.</summary>
    public MainWindow()
    {
        InitializeComponent();
        AppWindow.Closing += AppWindow_Closing;
    }

    private async void CheckButton_Click(object sender, RoutedEventArgs args)
    {
        SetReady(false);
        PrerequisiteText.Text = "Checking prerequisites.";
        try
        {
            var result = await Task.Run(_runner.CheckPrerequisites);
            PrerequisiteText.Text = result.Details;
        }
        catch (Exception exception)
        {
            PrerequisiteText.Text = $"Prerequisite check failed: {exception.Message}";
        }
        finally
        {
            SetReady(true);
        }
    }

    private async void RunButton_Click(object sender, RoutedEventArgs args)
    {
        var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        SetReady(false);
        CancelButton.IsEnabled = true;
        OutcomeText.Text = "Running";
        StatusText.Text = "Starting prerequisite checks.";
        EvidenceText.Text = "Evidence will be saved after cleanup.";

        var progress = new Progress<string>(message =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closeReady && ReferenceEquals(_cancellation, cancellation)
                    && _runTask is { IsCompleted: false })
                {
                    StatusText.Text = message;
                }
            });
        });
        _runTask = Task.Run(() => _runner.RunAsync(progress, cancellation.Token));
        try
        {
            var result = await _runTask;
            if (!_closeReady)
            {
                OutcomeText.Text = result.Outcome.ToString();
                StatusText.Text = result.Summary;
                EvidenceText.Text = result.EvidencePath;
            }
        }
        catch (Exception exception)
        {
            if (!_closeReady)
            {
                OutcomeText.Text = "Failed";
                StatusText.Text = $"The run or evidence persistence failed: {exception.Message}";
                EvidenceText.Text = "Evidence could not be saved.";
            }
        }
        finally
        {
            _runTask = null;
            cancellation.Dispose();
            _cancellation = null;
            if (!_closeReady)
            {
                SetReady(true);
                CancelButton.IsEnabled = false;
            }
        }
    }

    private async void EvaluationButton_Click(object sender, RoutedEventArgs args)
    {
        EvaluationSample? sample = EvaluationSampleSelector.SelectedIndex switch
        {
            0 => EvaluationSample.Correct,
            1 => EvaluationSample.Incorrect,
            2 => EvaluationSample.Tampered,
            _ => null
        };
        if (sample is null)
        {
            EvaluationOutcomeText.Text = "Blocked";
            EvaluationStatusText.Text = "Select a sample before starting Evaluation.";
            return;
        }

        var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        SetReady(false);
        EvaluationCancelButton.IsEnabled = true;
        EvaluationOutcomeText.Text = "Running";
        EvaluationStatusText.Text = "Starting prerequisite checks.";
        EvaluationTimingText.Text = "Limit and elapsed time will be available after Evaluation.";
        EvaluationOutputText.Text = "No check output available yet.";
        EvaluationEvidenceText.Text = "Evidence will be saved after cleanup.";
        EvaluationProjectText.Text = "Project archive will be saved when available.";

        var progress = new Progress<string>(message =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closeReady && ReferenceEquals(_cancellation, cancellation)
                    && _evaluationTask is { IsCompleted: false })
                {
                    EvaluationStatusText.Text = message;
                }
            });
        });
        _evaluationTask = Task.Run(() => _evaluationRunner.RunAsync(sample.Value, progress, cancellation.Token));
        try
        {
            var result = await _evaluationTask;
            if (!_closeReady)
            {
                ShowEvaluationResult(result);
            }
        }
        catch (Exception exception)
        {
            if (!_closeReady)
            {
                EvaluationOutcomeText.Text = "InfrastructureFailure";
                EvaluationStatusText.Text = $"The Evaluation or evidence persistence failed: {exception.Message}";
                EvaluationTimingText.Text = "Limit and elapsed time are not available.";
                EvaluationOutputText.Text = "Check output is not available.";
                EvaluationEvidenceText.Text = "Final evidence could not be saved; see the status for any retained path.";
                EvaluationProjectText.Text = "Project archive: unavailable.";
            }
        }
        finally
        {
            _evaluationTask = null;
            cancellation.Dispose();
            _cancellation = null;
            if (!_closeReady)
            {
                SetReady(true);
                EvaluationCancelButton.IsEnabled = false;
            }
        }
    }

    private void ShowEvaluationResult(EvaluationRunResult result)
    {
        EvaluationOutcomeText.Text = result.Outcome.ToString();
        EvaluationStatusText.Text = result.Summary;
        if (result.Outcome != result.EvaluationOutcomeBeforeCapture)
        {
            EvaluationStatusText.Text += $" Outcome before capture: {result.EvaluationOutcomeBeforeCapture}.";
        }
        EvaluationStatusText.Text += result.CheckStarted
            ? $" Check exit: {result.CheckExitCode?.ToString() ?? "unavailable"}."
            : " The check did not start.";

        string elapsed = result.EvaluationElapsedMilliseconds is double milliseconds
            ? $"{milliseconds / 1000:0.000} s"
            : "not recorded";
        EvaluationTimingText.Text = $"Limit: {result.EvaluationLimitMilliseconds / 1000:0.###} s; elapsed: {elapsed}.";
        string output = result.CheckStandardOutput ?? "(not available)";
        string error = result.CheckStandardError ?? "(not available)";
        EvaluationOutputText.Text = $"Standard output:\n{output}\nStandard error:\n{error}";
        if (result.OutputTruncated)
        {
            EvaluationOutputText.Text += "\nOutput was truncated.";
        }

        EvaluationEvidenceText.Text = $"Evidence: {result.EvidencePath}";
        EvaluationProjectText.Text = result.ProjectArchivePath is null
            ? "Project archive: unavailable."
            : $"Project archive: {result.ProjectArchivePath}";
    }

    private void CancelButton_Click(object sender, RoutedEventArgs args)
    {
        _cancellation?.Cancel();
        CancelButton.IsEnabled = false;
        StatusText.Text = "Cancellation requested; waiting for cleanup.";
    }

    private void EvaluationCancelButton_Click(object sender, RoutedEventArgs args)
    {
        _cancellation?.Cancel();
        EvaluationCancelButton.IsEnabled = false;
        EvaluationStatusText.Text = "Cancellation requested; waiting for cleanup.";
    }

    private void SetReady(bool ready)
    {
        bool enabled = ready && !_waitingForClose && !_closeReady
            && _runTask is null && _evaluationTask is null;
        CheckButton.IsEnabled = enabled;
        RunButton.IsEnabled = enabled;
        EvaluationButton.IsEnabled = enabled;
        EvaluationSampleSelector.IsEnabled = enabled;
    }

    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        var fixtureTask = _runTask;
        var evaluationTask = _evaluationTask;
        if (_closeReady || (fixtureTask is null && evaluationTask is null))
        {
            return;
        }

        args.Cancel = true;
        if (_waitingForClose)
        {
            return;
        }

        _waitingForClose = true;
        _cancellation?.Cancel();
        CancelButton.IsEnabled = false;
        EvaluationCancelButton.IsEnabled = false;
        SetReady(false);
        if (fixtureTask is not null)
        {
            StatusText.Text = "Cancellation requested; waiting for cleanup before closing.";
        }
        else
        {
            EvaluationStatusText.Text = "Cancellation requested; waiting for cleanup before closing.";
        }
        try
        {
            bool failed = fixtureTask is not null
                ? (await fixtureTask).Outcome == FixtureOutcome.Failed
                : (await evaluationTask!).Outcome == EvaluationOutcome.InfrastructureFailure;
            if (failed)
            {
                _waitingForClose = false;
                SetReady(true);
                return;
            }

            _closeReady = true;
            Close();
        }
        catch (Exception exception)
        {
            if (fixtureTask is not null)
            {
                OutcomeText.Text = "Failed";
                StatusText.Text = $"Cleanup or evidence persistence failed: {exception.Message}";
            }
            else
            {
                EvaluationOutcomeText.Text = "InfrastructureFailure";
                EvaluationStatusText.Text = $"Cleanup or evidence persistence failed: {exception.Message}";
            }
            _waitingForClose = false;
            SetReady(true);
        }
    }
}
