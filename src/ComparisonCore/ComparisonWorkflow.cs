using System.Collections.Immutable;

namespace ComparisonCore;

public sealed partial class ComparisonWorkflow(string historyDirectory, IRunExecutor executor, IRunEvaluator evaluator,
    IComparisonPreflight? preflight = null) : IDisposable
{
    private readonly ComparisonHistory _history = Recover(new(historyDirectory), executor);
    private readonly SemaphoreSlim _execution = new(1, 1);
    private sealed record PendingReview(Guid? ComparisonId = null);
    /// <summary>The largest schedule a Comparison may hold; each Run can take ten minutes, so this is about a week.</summary>
    public const int MaxPlannedRuns = 1000;
    private PendingReview? _pendingReview;
    private readonly Lock _runGate = new();
    private CancellationTokenSource? _currentRun;
    private const int MaxRunEvents = 5000;
    private const string UnreadableRun = "The retained Run record was unreadable. Its outcome and measurements are unavailable.";
    private bool _disposed;

    public Comparison CreateComparison(IEnumerable<TaskDefinition> tasks, IEnumerable<Configuration> configurations, int repetitions = 3)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (preflight is not null)
        {
            throw new ComparisonBlockedException("Prepare and review the Comparison before starting it.");
        }
        return SaveComparison(new(Guid.NewGuid(), [.. tasks], [.. configurations], repetitions));
    }

    /// <summary>Lists the Model strategies the runtime offers the signed-in account. No model request is sent.</summary>
    public async Task<ImmutableArray<StrategyAvailability>> DiscoverStrategiesAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (preflight is null)
        {
            throw new ComparisonBlockedException("Model strategy discovery is not configured.");
        }
        await _execution.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await preflight.DiscoverStrategiesAsync(cancellationToken);
        }
        finally
        {
            _execution.Release();
        }
    }

    /// <summary>Saves a named Configuration choice. Pass <paramref name="id"/> to replace a saved Configuration.</summary>
    public SavedConfiguration SaveConfiguration(ConfigurationDraft draft, Guid? id = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RefuseCredential(draft);
        ValidateConfiguration(draft);
        string name = draft.Name.Trim();
        var saved = new SavedConfiguration(id ?? Guid.NewGuid(), draft with { Name = name }, DateTimeOffset.UtcNow);
        if (id is { } existing && _history.ReadConfigurations().All(configuration => configuration.Id != existing))
        {
            throw new KeyNotFoundException($"No saved Configuration with ID {existing}.");
        }
        if (_history.ReadConfigurations().Any(configuration => configuration.Id != saved.Id
            && string.Equals(configuration.Draft.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException($"A Configuration named '{name}' is already saved.", nameof(draft));
        }
        _history.Save(saved);
        return saved;
    }

    public ImmutableArray<SavedConfiguration> GetSavedConfigurations()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _history.ReadConfigurations();
    }

    private void RefuseCredential(ConfigurationDraft draft)
    {
        if (preflight is not null && draft.SettingsText().Any(preflight.ContainsCredential))
        {
            throw new UnsafeDraftException("The Configuration contains the configured Copilot credential, so it was not saved.");
        }
    }

    /// <summary>The most available or denied tool names one Configuration may list; the runtime may support fewer.</summary>
    public const int MaxConfigurationTools = 32;

    /// <summary>The most local MCP servers one Configuration may list; each may allow at most <see cref="MaxMcpTools"/> tools.</summary>
    public const int MaxMcpServers = 4;
    public const int MaxMcpTools = 16;

    private static void ValidateConfiguration(ConfigurationDraft draft)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(draft.Name);
        if (draft.Name.Trim().Length > 64 || draft.Name.Any(char.IsControl) || !Enum.IsDefined(draft.Strategy.Kind)
            || (draft.Strategy.Kind == ModelStrategyKind.Fixed
                ? draft.Strategy.ModelId is not { Length: > 0 and <= 128 } model || model.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
                : draft.Strategy.ModelId is not null))
        {
            throw new ArgumentException("A Configuration needs a name of at most 64 characters and a fixed model ID, or Auto or "
                + "Fusion without one.", nameof(draft));
        }
        static bool Listed(ImmutableArray<string> tools) => tools.IsDefault || (tools.Length <= MaxConfigurationTools
            && tools.All(tool => tool is { Length: > 0 and <= 64 } && !tool.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))));
        if (!Listed(draft.AvailableTools) || !Listed(draft.DeniedTools)
            || draft.ReasoningEffort is { } effort && (effort.Length is 0 or > 32 || !effort.All(char.IsAsciiLetterOrDigit)))
        {
            throw new ArgumentException($"A Configuration may list at most {MaxConfigurationTools} available and denied tools, each "
                + "named without spaces in at most 64 characters, and a reasoning effort of at most 32 letters or digits.", nameof(draft));
        }
        if (!Enum.IsDefined(draft.TaskNetwork))
        {
            throw new ArgumentException("Choose a defined Task network policy.", nameof(draft));
        }
        draft.Advanced?.Validate();
        var servers = draft.McpServers.IsDefault ? [] : draft.McpServers;
        static bool Identifier(string? value, int length, bool tool) => value is { Length: > 0 } && value.Length <= length
            && value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || tool && (char.IsAsciiLetterUpper(c) || c is '_' or '-'));
        if (servers.Length > MaxMcpServers || servers.Any(server => server is null)
            || servers.Select(server => server.Name).Distinct(StringComparer.Ordinal).Count() != servers.Length
            || servers.Any(server => !Identifier(server.Name, 16, tool: false)
                || server.Command.IsDefaultOrEmpty || server.Command.Length > 16 || string.IsNullOrEmpty(server.Command[0])
                || server.Command.Any(argument => argument is null || argument.Length > 1024 || argument.Any(char.IsControl))
                || server.AllowedTools.IsDefaultOrEmpty || server.AllowedTools.Length > MaxMcpTools
                || server.AllowedTools.Any(tool => !Identifier(tool, 40, tool: true))
                || server.AllowedTools.Distinct(StringComparer.Ordinal).Count() != server.AllowedTools.Length
                || server.Contract is { } contract && (contract.Length is 0 or > 128 || contract.Any(char.IsControl))))
        {
            throw new ArgumentException($"A Configuration may list at most {MaxMcpServers} local MCP servers, each with a distinct "
                + "name of at most 16 lowercase letters or digits, a command of 1 to 16 arguments of at most 1024 characters "
                + $"without control characters, and 1 to {MaxMcpTools} distinct tool names of at most 40 letters, digits, '_' or '-'.",
                nameof(draft));
        }
        if (servers.Any(server => server.Command.Any(CarriesCredential)))
        {
            throw new ArgumentException("A local MCP server command may not carry a credential option such as --token or "
                + "API_KEY=value: commands are saved and recorded with the Configuration, and separately granted MCP credentials "
                + "are not supported.", nameof(draft));
        }
    }

    /// <summary>An option or assignment whose name suggests a credential, such as <c>--api-key</c> or <c>GITHUB_TOKEN=x</c>.</summary>
    private static bool CarriesCredential(string argument) => (argument.StartsWith('-') || argument.Contains('='))
        && CredentialName().IsMatch(argument.Split('=', 2)[0]);

    [System.Text.RegularExpressions.GeneratedRegex("token|secret|passw|api.?key|credential|auth|bearer",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex CredentialName();

    /// <summary>The runtime's Configuration options, each marked verified, experimental, unverified, or unsupported.</summary>
    public ImmutableArray<ConfigurationControl> GetConfigurationControls()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return preflight?.DescribeControls() ?? [];
    }

    /// <summary>Whether two Tasks' admitted Configurations carry the same local MCP contracts, in order.</summary>
    private static bool SameContracts(ImmutableArray<Configuration> first, ImmutableArray<Configuration> other) =>
        first.Length == other.Length && first.Zip(other).All(pair =>
            (pair.First.McpServers.IsDefault ? [] : pair.First.McpServers).Select(server => server.Contract).SequenceEqual(
                (pair.Second.McpServers.IsDefault ? [] : pair.Second.McpServers).Select(server => server.Contract)));

    private static bool KeepsSettings(Configuration prepared, ConfigurationDraft requested)
    {
        static bool Same(ImmutableArray<string> actual, ImmutableArray<string> expected) => !actual.IsDefault
            && actual.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        return (requested.AvailableTools.IsDefault || Same(prepared.Tools, requested.AvailableTools))
            && (requested.DeniedTools.IsDefault ? prepared.DeniedTools.IsDefaultOrEmpty : Same(prepared.DeniedTools, requested.DeniedTools))
            && prepared.ReasoningEffort == requested.ReasoningEffort
            && prepared.TaskNetwork == requested.TaskNetwork && prepared.WebTools == requested.WebTools
            && SameServers(prepared.McpServers, requested.McpServers)
            && (requested.Advanced ?? new()).HasSameInputs(prepared.Advanced);

        static bool SameServers(ImmutableArray<McpServerSettings> actual, ImmutableArray<McpServerSettings> expected)
        {
            var left = actual.IsDefault ? [] : actual;
            var right = expected.IsDefault ? [] : expected;
            return left.Length == right.Length && left.Zip(right).All(pair => pair.First.Name == pair.Second.Name
                && pair.First.Command.SequenceEqual(pair.Second.Command, StringComparer.Ordinal)
                && Same(pair.First.AllowedTools, pair.Second.AllowedTools));
        }
    }

    /// <summary>
    /// Prepares the edited Task and each saved Task in <see cref="ComparisonDraft.OtherTasks"/>, then reviews
    /// <see cref="ComparisonDraft.Repetitions"/> Runs per Task and Configuration, each from its Task's prepared starting
    /// state. Each Task and its preparation result are saved even when the Comparison is refused. Pass
    /// <paramref name="savedTaskId"/> to prepare a reopened Task again; its retained image digest is kept.
    /// </summary>
    public Task<Comparison> PrepareComparisonAsync(ComparisonDraft draft, Guid? savedTaskId = null,
        CancellationToken cancellationToken = default) =>
        PrepareComparisonAsync(draft, savedTaskId, WithdrawReview(), cancellationToken, useSavedDraft: false);

    /// <summary>
    /// A replacement attempt always withdraws the earlier approval, even when the replacement is refused. Installing its
    /// token before waiting lets a discard while this attempt is queued withdraw it too.
    /// </summary>
    private PendingReview WithdrawReview()
    {
        var preparing = new PendingReview();
        Interlocked.Exchange(ref _pendingReview, preparing);
        return preparing;
    }

    private async Task<Comparison> PrepareComparisonAsync(ComparisonDraft draft, Guid? savedTaskId, PendingReview preparing,
        CancellationToken cancellationToken, bool useSavedDraft)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (preflight is null)
        {
            throw new ComparisonBlockedException("Comparison preflight is not configured.");
        }
        if (draft.Configurations.IsDefaultOrEmpty)
        {
            throw new ComparisonBlockedException("Select at least one Configuration.");
        }
        var controls = preflight.DescribeControls();
        foreach (var configuration in draft.Configurations)
        {
            RefuseCredential(configuration);
            ValidateConfiguration(configuration);
            try
            {
                configuration.Advanced?.EnsureSupported(controls);
            }
            catch (ComparisonBlockedException exception)
            {
                throw new ComparisonBlockedException($"Configuration '{configuration.Name.Trim()}': {exception.Message}");
            }
        }
        if (draft.Configurations.Select(configuration => configuration.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count()
            != draft.Configurations.Length)
        {
            throw new ComparisonBlockedException("Each selected Configuration needs a distinct name.");
        }
        ImmutableArray<Guid> others = draft.OtherTasks.IsDefault ? [] : draft.OtherTasks;
        if (draft.Repetitions < 1
            || (long)draft.Repetitions * (others.Length + 1) * draft.Configurations.Length > MaxPlannedRuns)
        {
            throw new ComparisonBlockedException($"Enter a repetition count of at least one with at most {MaxPlannedRuns} "
                + "planned Runs in total.");
        }
        if (others.Distinct().Count() != others.Length || savedTaskId is { } edited && others.Contains(edited))
        {
            throw new ComparisonBlockedException("Select each Task once.");
        }
        draft = draft with { Configurations = [.. draft.Configurations.Select(configuration => configuration with { Name = configuration.Name.Trim() })] };

        await _execution.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var retained = savedTaskId is { } id
                ? _history.ReadTask(id) ?? throw new KeyNotFoundException($"No saved Task with ID {id}.") : null;
            var included = others.Select(other => _history.ReadTask(other)
                ?? throw new KeyNotFoundException($"No saved Task with ID {other}.")).ToArray();
            if (useSavedDraft)
            {
                // A rerun uses the saved Task as it is now, read under the gate, so it cannot overwrite a newer edit.
                draft = draft with { Task = retained!.Draft };
            }
            var (first, configurations) = await PrepareTaskAsync(draft, savedTaskId ?? Guid.NewGuid(), retained, cancellationToken);
            List<TaskDefinition> tasks = [first];
            foreach (var other in included)
            {
                try
                {
                    var (task, admitted) = await PrepareTaskAsync(draft with { Task = other.Draft }, other.Id, other, cancellationToken);
                    if (!SameContracts(configurations, admitted))
                    {
                        throw new ComparisonBlockedException("Its local MCP servers admitted different tools than the edited "
                            + "Task's, so the Configurations cannot be shared. Run it in a separate Comparison.");
                    }
                    tasks.Add(task);
                }
                catch (ComparisonBlockedException exception) when (exception is not UnsafeDraftException
                    && !cancellationToken.IsCancellationRequested)
                {
                    throw new ComparisonBlockedException($"Saved Task {other.Id} was refused: {exception.Message}");
                }
            }

            var comparison = SaveComparison(new(Guid.NewGuid(), [.. tasks], configurations, draft.Repetitions, RequiresPreflight: true));
            if (!ReferenceEquals(Interlocked.CompareExchange(ref _pendingReview, new(comparison.Id), preparing), preparing))
            {
                throw new ComparisonBlockedException("The draft changed during preflight. Review the new inputs.");
            }
            return comparison;
        }
        finally
        {
            _execution.Release();
        }
    }

    /// <summary>Prepares one Task, saves its preparation under <paramref name="taskId"/>, and returns it with that ID.</summary>
    private async Task<(TaskDefinition Task, ImmutableArray<Configuration> Configurations)> PrepareTaskAsync(
        ComparisonDraft draft, Guid taskId, SavedTask? retained, CancellationToken cancellationToken)
    {
        bool unchanged = retained?.Preparation.PreparedState is not null && retained.Draft.Commit == draft.Task.Commit
            && Recipe(retained.Draft.Packages) == Recipe(draft.Task.Packages)
            && retained.Draft.SetupCommand == draft.Task.SetupCommand;
        draft = draft with { RetainedState = unchanged ? retained!.Preparation.PreparedState : null };
        PreparedComparison prepared;
        try
        {
            prepared = await preflight!.PrepareAsync(draft, cancellationToken);
        }
        catch (UnsafeDraftException)
        {
            throw;
        }
        catch (TaskPreparationException exception)
        {
            SaveTask(taskId, draft, exception.Preparation, retained);
            throw;
        }
        catch (ComparisonBlockedException exception) when (!cancellationToken.IsCancellationRequested)
        {
            SaveTask(taskId, draft, new(PreparationStatus.Blocked, exception.Message), retained);
            throw;
        }
        cancellationToken.ThrowIfCancellationRequested();
        var preparation = prepared.Preparation ?? new(PreparationStatus.Blocked);
        var configurations = prepared.Configurations.IsDefault ? [] : prepared.Configurations;
        string? refusal = prepared.Task.Checks.IsDefaultOrEmpty
            || prepared.Task.Checks.Length != 1
            || string.IsNullOrWhiteSpace(prepared.Task.RepositoryPath)
            || string.IsNullOrWhiteSpace(prepared.Task.BaselineIdentity)
            || string.IsNullOrWhiteSpace(prepared.Task.Prompt)
            || string.IsNullOrWhiteSpace(prepared.Task.Checks[0].Command)
                ? "Preflight did not produce a pinned Task with a protected check."
            : configurations.Length != draft.Configurations.Length || configurations.Zip(draft.Configurations)
                .Any(pair => pair.First.Id != pair.Second.Name || pair.First.Strategy != pair.Second.Strategy)
                ? "Preflight did not keep every requested Model strategy, so none was substituted. Review the Configurations."
            : configurations.Zip(draft.Configurations).Any(pair => !KeepsSettings(pair.First, pair.Second))
                ? "Preflight changed a requested tool or reasoning setting, so the Configuration was not substituted. Review the Configurations."
            : draft.Task.Limits.CpuCount is not null || draft.Task.Limits.MemoryMiB is not null
                || draft.Task.Limits.RunTimeout != prepared.Task.RunTimeout
                || !TaskLimits.IsSupportedRunTimeout(prepared.Task.RunTimeout)
                ? $"The Run cannot carry the requested CPU, memory, or execution limits. Clear CPU and memory and set an "
                    + $"execution limit from {TaskLimits.MinRunTimeout.TotalMinutes:0} to {TaskLimits.MaxRunTimeout.TotalMinutes:0} minutes."
            : !IsImmutableEnvironment(prepared.Task.PreparedEnvironment)
                || preparation.Environment != prepared.Task.PreparedEnvironment
                ? "The prepared image is not pinned to an immutable digest. Use the app-owned package recipe."
            : preparation.Status != PreparationStatus.Ready || preparation.BaselineExitCode is null
                ? "The baseline Evaluation did not complete, so the Task cannot launch."
            : preparation.StartingCommit != prepared.Task.StartingCommit
                || string.IsNullOrWhiteSpace(preparation.PreparedState) || preparation.PreparedState != prepared.Task.PreparedState
                || (prepared.Task.SetupCommand ?? "") != draft.Task.SetupCommand
                ? "The prepared starting state was not retained for the reviewed Task."
            : null;
        if (refusal is not null)
        {
            SaveTask(taskId, draft, preparation with { Status = PreparationStatus.Blocked, Diagnostic = refusal }, retained);
            throw new ComparisonBlockedException(refusal);
        }
        SaveTask(taskId, draft, preparation, retained);
        var check = prepared.Task.Checks[0];
        return (prepared.Task with
        {
            Id = taskId.ToString(),
            Checks = [check with { Withheld = check.Withheld || draft.Task.WithholdCheck }]
        }, configurations);
    }

    public void DiscardReview() => Interlocked.Exchange(ref _pendingReview, null);

    public ImmutableArray<SavedTask> GetSavedTasks()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _history.ReadTasks();
    }

    public SavedTask GetSavedTask(Guid taskId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _history.ReadTask(taskId) ?? throw new KeyNotFoundException($"No saved Task with ID {taskId}.");
    }

    private void SaveTask(Guid id, ComparisonDraft review, TaskPreparation preparation, SavedTask? retained)
    {
        var draft = review.Task;
        // A recipe is mutable upstream (package archives change); a saved Task keeps the digest it first resolved to,
        // and setup is not rerun for unchanged inputs, so its prepared starting state is kept too.
        if (retained?.Preparation.Environment is { } pinned && Recipe(retained.Draft.Packages) == Recipe(draft.Packages))
        {
            if (preparation.Environment is { } resolved && pinned != resolved)
            {
                throw new ComparisonBlockedException($"The Task's package recipe now resolves to {resolved}, not its retained "
                    + $"image {pinned}. The saved Task was not changed and no Run was prepared. Save it as a new Task to adopt the new image.");
            }
            preparation = preparation with { Environment = pinned };
        }
        if (review.RetainedState is { } state)
        {
            if (preparation.PreparedState is { } prepared && prepared != state)
            {
                throw new ComparisonBlockedException("Preparation did not reuse the Task's retained starting state, which may be "
                    + "missing from the app cache. The saved Task was not changed and no Run was prepared. Save it as a new Task "
                    + "to prepare a new starting state.");
            }
            preparation = preparation with { PreparedState = state };
        }
        _history.Save(new SavedTask(id, draft with { Commit = preparation.StartingCommit ?? draft.Commit }, preparation,
            DateTimeOffset.UtcNow));
    }

    private static string Recipe(string packages) =>
        string.Join(' ', packages.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static bool IsImmutableEnvironment(string identity) =>
        System.Text.RegularExpressions.Regex.IsMatch(identity, @"\Asha256:[0-9a-f]{64}@sha256:[0-9a-f]{64}\z");

    private Comparison SaveComparison(Comparison comparison)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(comparison.Repetitions, "repetitions");
        if (comparison.Tasks.IsEmpty || comparison.Configurations.IsEmpty)
        {
            throw new ArgumentException("A Comparison requires at least one Task and Configuration.");
        }
        ValidateIds(comparison.Tasks.Select(task => task.Id));
        ValidateIds(comparison.Configurations.Select(configuration => configuration.Id));
        foreach (var task in comparison.Tasks)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(task.StartingCommit);
            ArgumentException.ThrowIfNullOrWhiteSpace(task.PreparedEnvironment);
            if (task.RunTimeout <= TimeSpan.Zero || task.EvaluationTimeout <= TimeSpan.Zero || task.Checks.IsDefault)
            {
                throw new ArgumentException("Tasks require positive timeouts and declared acceptance checks.", "tasks");
            }
            ValidateIds(task.Checks.Select(check => check.Id));
        }
        if ((long)comparison.Tasks.Length * comparison.Configurations.Length * comparison.Repetitions > MaxPlannedRuns)
        {
            throw new ArgumentException($"A Comparison can schedule at most {MaxPlannedRuns} Runs.", nameof(comparison));
        }
        _history.Add(comparison);
        return comparison;
    }

    public Comparison GetComparison(Guid comparisonId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _history.ReadComparison(comparisonId);
    }

    public ImmutableArray<Comparison> GetComparisons()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _history.ReadComparisons();
    }

    public int QuarantinedHistoryRows
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _history.QuarantinedRows;
        }
    }

    public bool HasPendingArtifactDeletions
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _history.HasPendingArtifactDeletions;
        }
    }

    public bool ExportRunEvidence(Guid comparisonId, string destination, IEnumerable<string> knownSecrets,
        CancellationToken cancellationToken = default, IProgress<int>? runsWritten = null)
    {
        EnterHistoryOperation();
        try
        {
            return RunEvidenceExport.Write(this, comparisonId, destination, knownSecrets, IsCredential, cancellationToken, runsWritten);
        }
        finally
        {
            _execution.Release();
        }
    }

    public void DeleteComparison(Guid comparisonId)
    {
        EnterHistoryOperation();
        try
        {
            _history.DeleteComparison(comparisonId);
            if (Volatile.Read(ref _pendingReview) is { } pending && pending.ComparisonId == comparisonId)
            {
                Interlocked.CompareExchange(ref _pendingReview, null, pending);
            }
            _history.FinishArtifactDeletions(executor.DeleteRetainedEvidence);
        }
        finally
        {
            _execution.Release();
        }
    }

    private void EnterHistoryOperation()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_execution.Wait(0))
        {
            throw new InvalidOperationException("Wait for the current Comparison operation to finish.");
        }
        if (_disposed)
        {
            _execution.Release();
            throw new ObjectDisposedException(nameof(ComparisonWorkflow));
        }
    }

    public ImmutableArray<Run> GetRuns(Guid comparisonId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _history.ReadRuns(comparisonId);
    }

    public RunArtifacts GetArtifacts(Guid runId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _history.ReadArtifacts(runId);
    }

    /// <summary>The events persisted for a Run as they arrived, including those of a Run interrupted by a restart.</summary>
    public ImmutableArray<RunEvent> GetEvents(Guid runId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _history.ReadEvents(runId);
    }

    /// <summary>
    /// Cancels only the active Run. It is recorded as cancelled, and the next approved Run starts only after this Run's
    /// cleanup is verified. Returns false when no Run is active.
    /// </summary>
    public bool CancelCurrentRun()
    {
        lock (_runGate)
        {
            if (_currentRun is null)
            {
                return false;
            }
            _currentRun.Cancel();
            return true;
        }
    }

    /// <summary>
    /// Prepares a new Comparison from the current saved inputs of a prepared Comparison's Tasks, with the same
    /// Configurations and repetitions. Like any preparation it needs review and a confirmed Run count before
    /// <see cref="ExecuteAsync"/>; every Run starts from its Task's fresh prepared state in a new session. Nothing of the
    /// earlier Runs is resumed.
    /// </summary>
    public Task<Comparison> PrepareRerunAsync(Guid comparisonId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Like a replacement, a rerun request withdraws the pending review even when it is refused.
        var preparing = WithdrawReview();
        var comparison = _history.ReadComparison(comparisonId);
        if (!comparison.RequiresPreflight)
        {
            throw new ComparisonBlockedException("Only a prepared Comparison can be rerun. Create a new Comparison instead.");
        }
        if (comparison.Tasks.Any(task => !Guid.TryParse(task.Id, out _)))
        {
            throw new ComparisonBlockedException("This Comparison predates saved Task links, so it cannot be rerun. "
                + "Reopen its saved Task and prepare a new Comparison instead.");
        }
        var tasks = comparison.Tasks.Select(task => _history.ReadTask(Guid.Parse(task.Id))).ToArray();
        if (tasks.Any(task => task is null))
        {
            throw new ComparisonBlockedException("A Task of this Comparison is no longer saved, so it cannot be rerun.");
        }
        var draft = new ComparisonDraft(tasks[0]!.Draft,
            [.. comparison.Configurations.Select(configuration => new ConfigurationDraft(configuration.Id, configuration.Strategy,
                configuration.Tools, configuration.DeniedTools, configuration.ReasoningEffort, configuration.TaskNetwork,
                configuration.WebTools, configuration.McpServers.IsDefault ? default
                    : [.. configuration.McpServers.Select(server => server with { Contract = null })], configuration.Advanced))],
            Repetitions: comparison.Repetitions, OtherTasks: [.. tasks.Skip(1).Select(task => task!.Id)]);
        return PrepareComparisonAsync(draft, tasks[0]!.Id, preparing, cancellationToken, useSavedDraft: true);
    }

    /// <summary>Saves human review text on a terminal Run. Pass null to clear it.</summary>
    public void SetHumanReview(Guid runId, string? note)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (note is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(note);
            if (IsCredential(note))
            {
                throw new UnsafeDraftException("The human review contains the configured Copilot credential, so it was not saved.");
            }
        }
        _history.SetHumanReview(runId, note);
    }

    /// <summary>
    /// Starts the saved Comparison after the caller confirms its planned Run count. Each Run's typed events are persisted
    /// as they arrive and reported to <paramref name="progress"/>. Cancelling <paramref name="cancellationToken"/> stops
    /// the Comparison; <see cref="CancelCurrentRun"/> cancels only the active Run.
    /// </summary>
    public async Task ExecuteAsync(Guid comparisonId, int confirmedRunCount, CancellationToken cancellationToken = default,
        IProgress<RunEvent>? progress = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _execution.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var comparison = _history.ReadComparison(comparisonId);
            cancellationToken.ThrowIfCancellationRequested();
            if (confirmedRunCount != comparison.PlannedRunCount)
            {
                throw new ArgumentException("The confirmed Run count must match the saved Comparison plan.", nameof(confirmedRunCount));
            }
            if (comparison.RequiresPreflight || preflight is not null)
            {
                var reviewed = Volatile.Read(ref _pendingReview);
                if (preflight is null || reviewed?.ComparisonId != comparison.Id)
                {
                    throw new ComparisonBlockedException("This Comparison has no current approval. Prepare and review it again.");
                }
                try
                {
                    foreach (var task in comparison.Tasks)
                    {
                        await preflight.RevalidateAsync(new(task, comparison.Configurations), cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }
                catch
                {
                    Interlocked.CompareExchange(ref _pendingReview, null, reviewed);
                    throw;
                }
                if (!ReferenceEquals(Interlocked.CompareExchange(ref _pendingReview, null, reviewed), reviewed))
                {
                    throw new ComparisonBlockedException("The reviewed plan changed before dispatch.");
                }
            }
            _history.StartComparison(comparisonId);

            var plan = Schedule(comparison);

            string? stopped = null;
            for (int sequence = 0; sequence < plan.Count; sequence++)
            {
                var (task, repetition, configuration) = plan[sequence];
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (stopped is not null)
                    {
                        // Never dispatched: the previous workload's release is unverified, so no new workload may start.
                        AddNotStarted(comparisonId, sequence, task, repetition, configuration, RunOutcome.Error, stopped);
                        continue;
                    }
                    CleanupStatus? cleanup;
                    using (var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    {
                        lock (_runGate)
                        {
                            _currentRun = run;
                        }
                        try
                        {
                            cleanup = await ExecuteRunAsync(comparisonId, sequence, repetition, task, configuration,
                                comparison.RequiresPreflight, run.Token, cancellationToken, progress);
                        }
                        finally
                        {
                            lock (_runGate)
                            {
                                _currentRun = null;
                            }
                        }
                    }
                    if (cleanup == CleanupStatus.Unverified || (comparison.RequiresPreflight && cleanup != CleanupStatus.Verified))
                    {
                        stopped = "Not started: a previous Run's cleanup was not verified. Resolve it before running again.";
                    }
                }
                catch (Exception exception)
                {
                    // Every planned Run stays visible: the ones never dispatched are recorded before the stop propagates.
                    bool cancelled = exception is OperationCanceledException && cancellationToken.IsCancellationRequested;
                    try
                    {
                        int first = _history.ReadRuns(comparisonId).Any(run => run.Sequence == sequence)
                            ? sequence + 1 : sequence;
                        for (int remaining = first; remaining < plan.Count; remaining++)
                        {
                            var item = plan[remaining];
                            AddNotStarted(comparisonId, remaining, item.Task, item.Repetition, item.Configuration,
                                cancelled ? RunOutcome.Cancelled : RunOutcome.Error, cancelled
                                    ? "Not started: the Comparison was cancelled."
                                    : "Not started: the Comparison stopped after an unexpected failure.");
                        }
                    }
                    catch (Exception) when (!cancelled)
                    {
                        // The original failure is reported; the history that could not be written stays as last saved.
                    }
                    throw;
                }
            }
        }
        finally
        {
            _execution.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        if (!_execution.Wait(0))
        {
            throw new InvalidOperationException("Wait for Comparison execution to finish before disposing its history.");
        }
        _disposed = true;
        _history.Dispose();
        _execution.Release();
    }

    private void AddNotStarted(Guid comparisonId, int sequence, TaskDefinition task, int repetition,
        Configuration configuration, RunOutcome outcome, string diagnostic) =>
        _history.Add(NotStarted(comparisonId, sequence, task, repetition, configuration, outcome, diagnostic));

    private static Run NotStarted(Guid comparisonId, int sequence, TaskDefinition task, int repetition,
        Configuration configuration, RunOutcome outcome, string diagnostic) =>
        new(Guid.NewGuid(), comparisonId, sequence, repetition, task.Id, configuration.Id, outcome,
            RequestedStrategy: configuration.Strategy, Models: ModelAttribution.From(null), Diagnostic: diagnostic);

    /// <summary>Each Task's repetitions in order, rotating the Configuration order by one per repetition.</summary>
    internal static List<(TaskDefinition Task, int Repetition, Configuration Configuration)> Schedule(Comparison comparison)
    {
        var plan = new List<(TaskDefinition Task, int Repetition, Configuration Configuration)>(comparison.PlannedRunCount);
        foreach (var task in comparison.Tasks)
        {
            for (int repetition = 0; repetition < comparison.Repetitions; repetition++)
            {
                int start = repetition % comparison.Configurations.Length;
                for (int offset = 0; offset < comparison.Configurations.Length; offset++)
                {
                    int index = (int)(((long)start + offset) % comparison.Configurations.Length);
                    plan.Add((task, repetition, comparison.Configurations[index]));
                }
            }
        }
        return plan;
    }

    /// <summary>
    /// Records every scheduled slot of a started Comparison that has no Run, such as when the app stopped mid-Comparison,
    /// so each attempt stays inspectable. Nothing is dispatched.
    /// </summary>
    private static ComparisonHistory Recover(ComparisonHistory history, IRunExecutor executor)
    {
        try
        {
            try
            {
                history.FinishArtifactDeletions(executor.DeleteRetainedEvidence);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Retain the deletion queue and expose pending cleanup without hiding unaffected Comparisons.
            }
            foreach (var comparison in history.ReadStartedComparisons())
            {
                var runs = history.ReadRuns(comparison.Id);
                foreach (var run in runs)
                {
                    if (run is not { Outcome: RunOutcome.Interrupted, AgentOutcome: null, Usage: null, RuntimeUsage: null, Timing: null }
                        || run.Diagnostic == UnreadableRun
                        || executor.RecoverTelemetry(run.Id) is not { } recovered)
                    {
                        continue;
                    }
                    var usage = recovered.Usage?.WithoutInvalidCounts();
                    var diagnostic = run.Diagnostic;
                    if (recovered.Diagnostic is { } warning)
                    {
                        if (diagnostic is null)
                        {
                            diagnostic = warning;
                        }
                        else if (diagnostic != warning && !diagnostic.EndsWith("\n" + warning, StringComparison.Ordinal))
                        {
                            diagnostic += "\n" + warning;
                        }
                    }
                    history.Save(run with
                    {
                        Usage = usage, RuntimeUsage = recovered.RuntimeUsage, Timing = recovered.Timing,
                        Models = ModelAttribution.From(usage, recovered.ReportedModels),
                        Diagnostic = diagnostic
                    });
                }
                var recorded = runs.Select(run => run.Sequence).ToHashSet();
                var plan = Schedule(comparison);
                var quarantined = history.ReadQuarantinedRunSlots(comparison.Id);
                for (int sequence = 0; sequence < plan.Count; sequence++)
                {
                    if (!recorded.Contains(sequence))
                    {
                        var (task, repetition, configuration) = plan[sequence];
                        bool unreadable = quarantined.TryGetValue(sequence, out var saved);
                        var recovered = NotStarted(comparison.Id, sequence, task, repetition, configuration, RunOutcome.Interrupted,
                            unreadable ? UnreadableRun : "Not started: the app stopped before this Run. Start a fresh Comparison to run it.");
                        if (saved is not null && saved.Belongs(task.Id, configuration.Id, repetition))
                        {
                            recovered = recovered with { Id = Guid.ParseExact(saved.Id, "N") };
                        }
                        history.Add(recovered);
                    }
                }
            }
            return history;
        }
        catch
        {
            history.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Runs one attempt and returns the cleanup status it recorded. Cancelling <paramref name="token"/> alone cancels this Run
    /// and returns; cancelling <paramref name="comparisonToken"/> also stops the Comparison.
    /// </summary>
    private async Task<CleanupStatus?> ExecuteRunAsync(Guid comparisonId, int sequence, int repetition, TaskDefinition task,
        Configuration configuration, bool prepared, CancellationToken token, CancellationToken comparisonToken,
        IProgress<RunEvent>? progress)
    {
        Run run = new(Guid.NewGuid(), comparisonId, sequence, repetition, task.Id, configuration.Id, RunOutcome.InProgress,
            RequestedStrategy: configuration.Strategy);
        _history.Add(run);
        var events = new RunEvents(this, run.Id, sequence, progress);
        events.Add(RunEventKind.Started);
        void Save(Run final)
        {
            if (final.Outcome != RunOutcome.InProgress && events.Lost)
            {
                final = final with { Diagnostic = $"{final.Diagnostic} Some execution events could not be saved.".TrimStart() };
            }
            _history.Save(final);
            if (final.Outcome != RunOutcome.InProgress)
            {
                events.Add(RunEventKind.Ended, final.Outcome.ToString());
            }
        }
        try
        {
            var execution = await executor.ExecuteAsync(
                new(run.Id, task.StartingCommit, task.Prompt, task.PreparedEnvironment, task.RunTimeout, configuration,
                    task.RepositoryPath, task.BaselineIdentity, task.AgentEnvironment, task.PreparedState, events), token);
            if (execution.Outcome is not (RunOutcome.Finished or RunOutcome.Error or RunOutcome.TimedOut or RunOutcome.Cancelled))
            {
                throw new InvalidDataException("The executor returned no terminal Run outcome.");
            }
            bool canRetainArtifacts = !prepared || execution.Cleanup == CleanupStatus.Verified;
            var usage = execution.Usage?.WithoutInvalidCounts();
            run = run with
            {
                AgentOutcome = execution.Outcome, Usage = usage, Models = ModelAttribution.From(usage, execution.ReportedModels),
                Timing = execution.Timing,
                RuntimeUsage = execution.RuntimeUsage, Cleanup = execution.Cleanup ?? (prepared ? CleanupStatus.Unverified : null),
                Diagnostic = execution.Diagnostic,
                CandidateIdentity = canRetainArtifacts ? execution.CandidateIdentity : null
            };
            if (canRetainArtifacts && execution.Artifacts is { } artifacts)
            {
                _history.SaveArtifacts(run.Id, artifacts);
            }
            _history.Save(run);
            token.ThrowIfCancellationRequested();

            bool hasCandidate = execution.CandidateIdentity is not null && execution.CandidateArchive is { IsEmpty: false };
            if (execution.Outcome != RunOutcome.Cancelled && execution.Artifacts?.CodePatch is string patch
                && !task.Checks.IsEmpty && execution.Cleanup != CleanupStatus.Unverified
                && (!prepared || (execution.Cleanup == CleanupStatus.Verified && hasCandidate)))
            {
                var priorCleanup = run.Cleanup;
                if (prepared)
                {
                    run = run with { Cleanup = CleanupStatus.Unverified };
                    _history.Save(run);
                }
                events.Add(RunEventKind.Evaluating);
                var evaluation = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var reports = await evaluator.EvaluateAsync(
                        new(run.Id, task, patch, execution.CandidateIdentity, execution.CandidateArchive), token);
                    run = run with { Evaluation = EvaluationResult.FromReports(task.Checks, reports), Cleanup = priorCleanup };
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    // A cancelled evaluator has verified its release; an unverified one reports it as an infrastructure failure.
                    run = run with { Cleanup = priorCleanup };
                    throw;
                }
                catch (RunInfrastructureException exception)
                {
                    run = run with { Evaluation = new([], exception.Message), Cleanup = exception.Cleanup ?? priorCleanup };
                }
                finally
                {
                    run = run with { Timing = (run.Timing ?? new()) with { EvaluationElapsed = evaluation.Elapsed } };
                }
            }
            token.ThrowIfCancellationRequested();
            bool missingRequiredEvidence = prepared && execution.Outcome == RunOutcome.Finished
                && (execution.Artifacts?.CodePatch is null || !hasCandidate);
            Save(run with
            {
                Outcome = (missingRequiredEvidence || run.Cleanup == CleanupStatus.Unverified)
                    && execution.Outcome != RunOutcome.Cancelled ? RunOutcome.Error : execution.Outcome,
                Diagnostic = missingRequiredEvidence && run.Diagnostic is null
                    ? "The Run ended without a verified candidate and code diff." : run.Diagnostic
            });
            return run.Cleanup;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // An executor that stopped without reporting its cleanup leaves it unknown, which never counts as verified.
            var cleanup = run.Cleanup ?? CleanupStatus.Unverified;
            Save(run with { Outcome = RunOutcome.Cancelled, Cleanup = cleanup });
            if (comparisonToken.IsCancellationRequested)
            {
                throw;
            }
            return cleanup;
        }
        catch (RunInfrastructureException exception)
        {
            Save(run with
            {
                Outcome = RunOutcome.Error, Diagnostic = exception.Message, Models = run.Models ?? ModelAttribution.From(null),
                Cleanup = exception.Cleanup ?? (prepared ? CleanupStatus.Unverified : null)
            });
            return exception.Cleanup ?? (prepared ? CleanupStatus.Unverified : null);
        }
        catch (Exception)
        {
            // An unexpected failure ends this attempt now rather than leaving it running until restart.
            Save(run with
            {
                Outcome = RunOutcome.Interrupted, Models = run.Models ?? ModelAttribution.From(null),
                Cleanup = run.Cleanup ?? (prepared ? CleanupStatus.Unverified : null)
            });
            throw;
        }
    }

    private bool IsCredential(string value) => preflight?.ContainsCredential(value) == true;

    /// <summary>One Run's single ordered event writer: each event is persisted before it is reported.</summary>
    private sealed class RunEvents(ComparisonWorkflow owner, Guid runId, int sequence, IProgress<RunEvent>? progress)
        : IProgress<ExecutionEvent>
    {
        private static readonly System.Text.RegularExpressions.Regex Identifier = new(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z");
        private readonly Lock _gate = new();
        private int _count;

        public bool Lost { get; private set; }

        public void Report(ExecutionEvent value)
        {
            if (value.Kind is RunEventKind.Stage or RunEventKind.ToolStarted or RunEventKind.ToolCompleted
                or RunEventKind.ToolFailed or RunEventKind.Session or RunEventKind.PermissionDenied)
            {
                Add(value.Kind, value.Name);
            }
        }

        public void Add(RunEventKind kind, string? name = null)
        {
            if (name is not null && (!Identifier.IsMatch(name) || owner.IsCredential(name)))
            {
                name = null;
            }
            RunEvent runEvent;
            lock (_gate)
            {
                if (_count >= MaxRunEvents && kind != RunEventKind.Ended)
                {
                    Lost = true;
                    return;
                }
                _count++;
                runEvent = new(runId, sequence, DateTimeOffset.UtcNow, kind, name);
                try
                {
                    owner._history.AppendEvent(runEvent);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Lost = true;
                }
                // Reported under the same lock so live observers see the persisted order.
                try
                {
                    progress?.Report(runEvent);
                }
                catch (Exception)
                {
                    // An observer failure must never reach the Run's execution or release path; the event is saved.
                }
            }
        }
    }
    private static void ValidateIds(IEnumerable<string> ids)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in ids)
        {
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
            {
                throw new ArgumentException("Task, Configuration, and acceptance check IDs must be nonempty and unique within their lists.");
            }
        }
    }
}
