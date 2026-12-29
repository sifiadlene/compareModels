using System.Collections.Immutable;
using System.Text;
using ComparisonCore;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CompareModels.WinUI;

public sealed partial class MainWindow : Window
{
    private readonly ComparisonWorkflow? _workflow;
    private CancellationTokenSource? _operation;
    private ContentDialog? _confirmation;
    private bool _closeRequested;

    internal MainWindow(Func<ComparisonWorkflow> openWorkflow)
    {
        InitializeComponent();
        Closed += (_, args) =>
        {
            if (_operation is { } operation)
            {
                args.Handled = true;
                _closeRequested = true;
                _confirmation?.Hide();
                operation.Cancel();
                return;
            }
            _workflow?.Dispose();
        };
        try
        {
            _workflow = openWorkflow();
            RefreshHistory();
        }
        catch (Exception exception)
        {
            PrepareButton.IsEnabled = false;
            StatusText.Text = $"Could not open local history ({exception.GetType().Name}).";
        }
    }

    private void DraftChanged(object sender, TextChangedEventArgs args) => _workflow?.DiscardSingleRunReview();

    private void Cancel_Click(object sender, RoutedEventArgs args) => _operation?.Cancel();

    private async void Prepare_Click(object sender, RoutedEventArgs args)
    {
        if (_workflow is not { } workflow || _operation is not null)
        {
            return;
        }

        var draft = new SingleRunDraft(Repository.Text.Trim(), Commit.Text.Trim(), Prompt.Text, Image.Text.Trim(),
            CheckCommand.Text.Trim(), ReadArguments(CheckArguments.Text), Model.Text.Trim());
        using var operation = new CancellationTokenSource();
        _operation = operation;
        SetDraftEnabled(false);
        CancelButton.IsEnabled = true;
        Guid? selected = null;
        try
        {
            StatusText.Text = "Checking prerequisites and protected baseline. No model request will be sent.";
            var comparison = await Task.Run(() => workflow.PrepareSingleRunAsync(draft, operation.Token));
            operation.Token.ThrowIfCancellationRequested();
            selected = comparison.Id;
            StatusText.Text = "Ready for review. No Run has started.";
            _confirmation = new()
            {
                XamlRoot = Root.XamlRoot,
                Title = "Approve one Run?",
                Content = new ScrollViewer
                {
                    MaxHeight = 420,
                    Content = new TextBlock
                    {
                        Text = $"{Describe(comparison)}\n\nOne potentially billable Run, not a spending cap.",
                        TextWrapping = TextWrapping.Wrap
                    }
                },
                PrimaryButtonText = "Start one Run",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };
            if (await _confirmation.ShowAsync() != ContentDialogResult.Primary)
            {
                StatusText.Text = "Approval declined. No Run was started.";
                return;
            }
            _confirmation = null;
            operation.Token.ThrowIfCancellationRequested();
            StatusText.Text = "Rechecking prerequisites, then starting the approved Run.";
            await Task.Run(() => workflow.ExecuteAsync(comparison.Id, confirmedRunCount: 1, operation.Token));
            StatusText.Text = "Run attempt recorded. See the separate outcomes below.";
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
            workflow.DiscardSingleRunReview();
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

    private void SetDraftEnabled(bool enabled)
    {
        foreach (TextBox input in Form.Children.OfType<TextBox>())
        {
            input.IsEnabled = enabled;
        }
        PrepareButton.IsEnabled = enabled;
    }

    private void RefreshHistory(Guid? selected = null)
    {
        selected ??= (History.SelectedItem as HistoryItem)?.Comparison.Id;
        var items = _workflow!.GetComparisons().Select(comparison => new HistoryItem(comparison)).ToArray();
        History.ItemsSource = items;
        History.SelectedItem = items.FirstOrDefault(item => item.Comparison.Id == selected) ?? items.FirstOrDefault();
    }

    private void HistoryChanged(object sender, SelectionChangedEventArgs args)
    {
        Diff.Text = "Not available.";
        ResultText.Text = "";
        if (_workflow is not { } workflow || History.SelectedItem is not HistoryItem item)
        {
            return;
        }

        try
        {
            var comparison = item.Comparison;
            var text = new StringBuilder(Describe(comparison));
            if (workflow.GetRuns(comparison.Id).FirstOrDefault() is { } run)
            {
                text.Append($"\nRun: {run.Outcome}\nAgent: {Display(run.AgentOutcome)}" +
                    $"\nEvaluation: {Display(run.Evaluation?.Status)}\nCorrectness: {Display(run.Evaluation?.Correctness)}" +
                    $"\nAgent elapsed: {Display(run.Timing?.AgentElapsed)}\nCleanup: {Display(run.Cleanup)}" +
                    $"\nCandidate snapshot: {Display(run.CandidateIdentity)}");
                if (run.Diagnostic is { } diagnostic)
                {
                    text.Append($"\n{diagnostic}");
                }
                if (run.Evaluation is { } evaluation)
                {
                    if (evaluation.Diagnostic is { } evaluationDiagnostic)
                    {
                        text.Append($"\n{evaluationDiagnostic}");
                    }
                    foreach (var check in evaluation.Commands)
                    {
                        text.Append($"\n{check.CheckId}: {check.Outcome} {check.Diagnostic}".TrimEnd());
                    }
                }
                if (run.Usage is { } usage)
                {
                    text.Append($"\nToken usage ({usage.Completeness}): input {Display(usage.InputTokens)}, " +
                        $"output {Display(usage.OutputTokens)}, reasoning {Display(usage.ReasoningTokens)}, " +
                        $"cache read {Display(usage.CacheReadTokens)}, cache write {Display(usage.CacheWriteTokens)}");
                    if (usage.Attribution is { IsDefaultOrEmpty: false } entries)
                    {
                        foreach (var entry in entries)
                        {
                            text.Append($"\nModel {Display(entry.ModelId)}, agent {Display(entry.AgentId)}: input {Display(entry.InputTokens)}, " +
                                $"output {Display(entry.OutputTokens)}, reasoning {Display(entry.ReasoningTokens)}, " +
                                $"cache read {Display(entry.CacheReadTokens)}, cache write {Display(entry.CacheWriteTokens)}");
                        }
                    }
                }
                else
                {
                    text.Append("\nToken usage: Not available.");
                }
                if (run.RuntimeUsage is { } runtime)
                {
                    string completeness = runtime.IsPartial switch { true => "partial", false => "complete", null => "completeness unknown" };
                    text.Append($"\nRuntime usage: {runtime.Quantity} {runtime.Unit} ({completeness})");
                }
                Diff.Text = workflow.GetArtifacts(run.Id).CodePatch switch
                {
                    null => "Not available.",
                    "" => "No code changes.",
                    string patch => patch
                };
            }
            else
            {
                text.Append("\nNo Run was started.");
            }
            ResultText.Text = text.ToString();
        }
        catch (Exception exception)
        {
            ResultText.Text = $"Could not read retained evidence ({exception.GetType().Name}).";
        }
    }

    private static string Describe(Comparison comparison)
    {
        var task = comparison.Tasks[0];
        var config = comparison.Configurations[0];
        var command = task.Checks.FirstOrDefault();
        string arguments = command is not null && !command.Arguments.IsDefaultOrEmpty
            ? System.Text.Json.JsonSerializer.Serialize(command.Arguments) : "[]";
        return $"Repository: {Display(task.RepositoryPath)}\nCommit: {task.StartingCommit}\nTask image: {task.PreparedEnvironment}" +
            $"\nAgent image: {Display(task.AgentEnvironment)}" +
            $"\nAcceptance command: {command?.Command} {arguments}\nStrategy: {Display(config.Strategy.ModelId)}" +
            $"\nTools: {string.Join(", ", config.Tools)}\nPermissions: {string.Join(", ", config.Permissions)}" +
            $"\nRun limit: {task.RunTimeout:g}\nEvaluation limit: {task.EvaluationTimeout:g}\nPrompt: {task.Prompt}";
    }

    private static string Display(object? value) => value?.ToString() ?? "Not available.";

    private static ImmutableArray<string> ReadArguments(string text) => text.Length == 0 ? [] : [.. text.ReplaceLineEndings("\n").Split('\n')];

    private sealed record HistoryItem(Comparison Comparison)
    {
        public string Label => $"{Comparison.Configurations[0].Strategy.ModelId} | {Comparison.Id}";
    }
}
