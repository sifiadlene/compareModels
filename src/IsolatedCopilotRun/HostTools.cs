using ComparisonCore;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace IsolatedCopilotRun;

/// <summary>Raw executor outcome: <c>completed</c>, <c>timeout</c> or <c>oversize</c> (no partial output).</summary>
public sealed record ExecutorProcessResult(string Status, int? ExitCode, string Output);

public delegate Task<ExecutorProcessResult> ExecutorToolRunner(
    IReadOnlyList<string> commandLine, string? standardInput, TimeSpan timeout, CancellationToken cancellationToken);

/// <summary>Model-visible outcome: <c>completed</c>, <c>failed</c> or <c>rejected</c>.</summary>
public sealed record HostToolResult(string Status, string Output, int? ExitCode, string? Reason);

/// <summary>
/// Entry points for the host-owned <c>bash</c>, <c>view</c>, <c>edit</c>, <c>create</c>, <c>grep</c> and
/// <c>glob</c> tools. Every effect is one argv run by <paramref name="run"/> in the token-free executor
/// under <c>confine-workspace</c>, a kernel-enforced Landlock ruleset that permits writes only beneath
/// <c>/workspace</c> (file tools may also read only <c>/workspace</c> and <c>/usr</c>); the host never
/// touches the workspace itself. Calls are serialised, and every call is recorded in
/// <c>tools.jsonl</c> without raw arguments or output.
/// </summary>
/// <remarks>
/// Once <c>stop</c> is cancelled (the Run was cancelled or reached its deadline) no further call is dispatched and the
/// call in flight is cancelled. Each call is reported to <c>events</c> by tool name only.
/// </remarks>
public sealed class HostToolHandlers(ExecutorToolRunner run, Func<Task> killWorkload, EvidenceStore evidence,
    IProgress<ExecutionEvent>? events = null, CancellationToken stop = default, Configuration? configuration = null)
{
    public const int MaxArgumentLength = 16 * 1024;
    public const int MaxFileBytes = 1024 * 1024;
    public const int DefaultBashTimeoutSeconds = 120;
    public const int MaxBashTimeoutSeconds = 600;
    public static readonly TimeSpan FileToolTimeout = TimeSpan.FromSeconds(30);
    public const string ConfineWorkspace = "/opt/sandbox/confine-workspace";
    private const string ConfinementUnavailable = "confine-workspace: unavailable\n";
    private const string PathOutside = "path outside /workspace";
    private const string Confine =
        "confine() { r=$(realpath -m -- \"$1\") || exit 86; " +
        "case \"$r\" in /workspace|/workspace/*) printf '%s' \"$r\" ;; *) exit 86 ;; esac; }; ";
    private const string ViewScript = Confine +
        "p=$(confine \"$1\") || exit 86; if [ -d \"$p\" ]; then exec ls -1Ap -- \"$p\"; " +
        "elif [ -f \"$p\" ]; then exec cat -- \"$p\"; else exit 88; fi";
    private const string CreateScript = Confine +
        "p=$(confine \"$1\") || exit 86; if [ -e \"$p\" ] || [ -L \"$p\" ]; then exit 87; fi; " +
        "mkdir -p -- \"${p%/*}\" || exit 1; set -C; cat > \"$p\"";
    private const string EditScript = Confine +
        "p=$(confine \"$1\") || exit 86; [ -f \"$p\" ] || exit 88; " +
        "[ \"$(stat -c %s -- \"$p\")\" -le 1048576 ] || exit 89; exec perl -e \"$4\" -- \"$p\" \"$2\" \"$3\"";
    private const string EditProgram =
        "my ($p, $o, $n) = @ARGV; open(my $f, '+<:raw', $p) or exit 88; my $c = do { local $/; <$f> } // ''; " +
        "my $i = index($c, $o); if ($i < 0 || index($c, $o, $i + 1) >= 0) { exit 90 } " +
        "substr($c, $i, length $o) = $n; length($c) <= 1048576 or exit 89; " +
        "seek($f, 0, 0) or exit 1; print $f $c or exit 1; truncate($f, tell $f) or exit 1; close $f or exit 1; " +
        "print \"edited\\n\"";
    private const string GrepScript = Confine +
        "p=$(confine \"$2\") || exit 86; grep -rnI -e \"$1\" -- \"$p\"; s=$?; [ $s -eq 1 ] && exit 0; exit $s";
    private const string GlobScript =
        "p=$(realpath -m -- \"$2\") || exit 86; case \"$p\" in /workspace|/workspace/*) ;; *) exit 86 ;; esac; " +
        "cd -- \"$p\" || exit 88; shopt -s globstar nullglob dotglob; IFS=; for f in $1; do " +
        "[ -e \"$f\" ] || [ -L \"$f\" ] || continue; r=$(realpath -m -- \"$f\"); " +
        "case \"$r\" in /workspace|/workspace/*) printf '%s\\n' \"$r\" ;; esac; done";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _poisoned;

    public static HostToolHandlers ForExecutor(MxcExecutor executor, EvidenceStore evidence,
        IProgress<ExecutionEvent>? events = null, CancellationToken stop = default, Configuration? configuration = null) => new(
        executor.RunToolAsync,
        executor.KillWorkloadAsync,
        evidence,
        events,
        stop,
        configuration);

    public Task<HostToolResult> BashAsync(string command, int? timeoutSeconds = null, CancellationToken cancellationToken = default) =>
        InvokeAsync("bash", [command, timeoutSeconds?.ToString() ?? ""], () =>
        {
            int seconds = timeoutSeconds ?? DefaultBashTimeoutSeconds;
            return !IsArgument(command, allowEmpty: false) ? Deny("invalid command")
                : seconds is < 1 or > MaxBashTimeoutSeconds ? Deny("invalid timeout")
                : new Dispatch([ConfineWorkspace, "bash", "/bin/bash", "-c", command], null, TimeSpan.FromSeconds(seconds), FileTool: false);
        }, cancellationToken);

    public Task<HostToolResult> ViewAsync(string path, CancellationToken cancellationToken = default) =>
        InvokeAsync("view", [path], () => ResolvePath(path) is { } resolved
            ? FileDispatch(ViewScript, [resolved])
            : Deny(PathOutside), cancellationToken);

    public Task<HostToolResult> CreateAsync(string path, string fileText, CancellationToken cancellationToken = default) =>
        InvokeAsync("create", [path, fileText], () =>
            ResolvePath(path) is not { } resolved ? Deny(PathOutside)
            : fileText is null || Encoding.UTF8.GetByteCount(fileText) > MaxFileBytes ? Deny("invalid file text")
            : FileDispatch(CreateScript, [resolved], fileText), cancellationToken);

    public Task<HostToolResult> EditAsync(string path, string oldStr, string newStr, CancellationToken cancellationToken = default) =>
        InvokeAsync("edit", [path, oldStr, newStr], () =>
            ResolvePath(path) is not { } resolved ? Deny(PathOutside)
            : !IsArgument(oldStr, allowEmpty: false) || !IsArgument(newStr, allowEmpty: true) ? Deny("invalid edit strings")
            : FileDispatch(EditScript, [resolved, oldStr, newStr, EditProgram]), cancellationToken);

    public Task<HostToolResult> GrepAsync(string pattern, string? path = null, CancellationToken cancellationToken = default) =>
        InvokeAsync("grep", [pattern, path ?? ""], () =>
            !IsArgument(pattern, allowEmpty: false) ? Deny("invalid pattern")
            : ResolvePath(path ?? PermissionPolicy.Workspace) is not { } resolved ? Deny(PathOutside)
            : FileDispatch(GrepScript, [pattern, resolved]), cancellationToken);

    public Task<HostToolResult> GlobAsync(string pattern, string? path = null, CancellationToken cancellationToken = default) =>
        InvokeAsync("glob", [pattern, path ?? ""], () =>
            !IsArgument(pattern, allowEmpty: false) || pattern.StartsWith('/') || pattern.Split('/').Contains("..")
                ? Deny(PathOutside)
            : ResolvePath(path ?? PermissionPolicy.Workspace) is not { } resolved ? Deny(PathOutside)
            : new Dispatch([ConfineWorkspace, "files", "/bin/bash", "-c", GlobScript, "bash", pattern, resolved], null,
                FileToolTimeout, FileTool: true),
            cancellationToken);

    private sealed record Dispatch(
        string[] CommandLine, string? StandardInput, TimeSpan Timeout, bool FileTool, string? Rejection = null);

    private static Dispatch Deny(string reason) => new([], null, TimeSpan.Zero, FileTool: false, reason);

    private static Dispatch FileDispatch(string script, string[] arguments, string? standardInput = null) =>
        new([ConfineWorkspace, "files", "/bin/sh", "-c", script, "sh", .. arguments], standardInput, FileToolTimeout, FileTool: true);

    private static HostToolResult Reject(string reason) => new("rejected", "", null, reason);

    /// <summary>
    /// Runs one MCP tool call with the same gating as a host tool: the Configuration check, the stop signal, serialisation,
    /// <c>tools.jsonl</c> and events. <paramref name="execute"/> owns its workload's cleanup.
    /// </summary>
    public Task<HostToolResult> InvokeMcpAsync(string tool, string argumentsJson,
        Func<CancellationToken, Task<HostToolResult>> execute, CancellationToken cancellationToken) =>
        InvokeAsync(tool, [argumentsJson], execute, () => Task.FromResult(true), cancellationToken);

    private Task<HostToolResult> InvokeAsync(
        string tool, string?[] arguments, Func<Dispatch> prepare, CancellationToken cancellationToken) =>
        InvokeAsync(tool, arguments, token => ExecuteAsync(prepare, token), CleanupAsync, cancellationToken);

    private async Task<HostToolResult> InvokeAsync(string tool, string?[] arguments,
        Func<CancellationToken, Task<HostToolResult>> execute, Func<Task<bool>> cleanup, CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.UtcNow;
        string argumentsSha256 = Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes(string.Join('\0', arguments.Select(argument => argument ?? "")))));
        HostToolResult result;
        using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop);
        try
        {
            await _gate.WaitAsync(call.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Ended(tool, argumentsSha256, started);
        }
        try
        {
            if (stop.IsCancellationRequested)
            {
                return Ended(tool, argumentsSha256, started);
            }
            if (configuration is not null && (!SdkRuntimeGate.SessionTools(configuration).Contains(tool)
                || (!configuration.DeniedTools.IsDefault && configuration.DeniedTools.Contains(tool))))
            {
                var denied = Reject("tool not permitted by the Configuration");
                Record(tool, argumentsSha256, denied, started);
                events?.Report(new(RunEventKind.PermissionDenied, tool));
                return denied;
            }
            events?.Report(new(RunEventKind.ToolStarted, tool));
            result = await execute(call.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && stop.IsCancellationRequested)
        {
            await cleanup();
            return Ended(tool, argumentsSha256, started);
        }
        catch (OperationCanceledException)
        {
            await cleanup();
            Record(tool, argumentsSha256, Reject("cancelled"), started);
            events?.Report(new(RunEventKind.ToolFailed, tool));
            throw;
        }
        finally
        {
            _gate.Release();
        }

        Record(tool, argumentsSha256, result, started);
        events?.Report(new(result.Status == "completed" ? RunEventKind.ToolCompleted : RunEventKind.ToolFailed, tool));
        return result;
    }

    private HostToolResult Ended(string tool, string argumentsSha256, DateTimeOffset started)
    {
        var result = Reject("run ended");
        Record(tool, argumentsSha256, result, started);
        events?.Report(new(RunEventKind.ToolFailed, tool));
        return result;
    }

    private async Task<HostToolResult> ExecuteAsync(Func<Dispatch> prepare, CancellationToken cancellationToken)
    {
        if (_poisoned)
        {
            return Reject("executor cleanup unverified");
        }

        var dispatch = prepare();
        if (dispatch.Rejection is not null)
        {
            return Reject(dispatch.Rejection);
        }

        if (dispatch.CommandLine.Any(evidence.ContainsSecret)
            || (dispatch.StandardInput is not null && evidence.ContainsSecret(dispatch.StandardInput)))
        {
            return Reject("argument contains a registered secret");
        }

        ExecutorProcessResult outcome;
        try
        {
            outcome = await run(dispatch.CommandLine, dispatch.StandardInput, dispatch.Timeout, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await CleanupAsync();
            return Reject("executor failure");
        }

        if ((outcome.Status != "completed" || !dispatch.FileTool) && !await CleanupAsync())
        {
            return Reject("executor cleanup unverified");
        }

        return outcome switch
        {
            { Status: "timeout" } => Reject($"timed out after {dispatch.Timeout.TotalSeconds:0} seconds"),
            { Status: "oversize" } => Reject($"output exceeds {MxcRoles.OutputLimit} bytes"),
            { Status: not "completed" } => Reject("executor failure"),
            _ when evidence.ContainsSecret(outcome.Output) => Reject("output contains a registered secret"),
            { ExitCode: 91, Output: ConfinementUnavailable } => Reject("workspace confinement unavailable"),
            { ExitCode: 86 } when dispatch.FileTool => Reject(PathOutside),
            { ExitCode: 87 } when dispatch.FileTool => new("failed", "", 87, "path already exists"),
            { ExitCode: 88 } when dispatch.FileTool => new("failed", "", 88, "path not found or wrong type"),
            { ExitCode: 89 } when dispatch.FileTool => new("failed", "", 89, $"file exceeds {MaxFileBytes} bytes"),
            { ExitCode: 90 } when dispatch.FileTool => new("failed", "", 90, "old_str must occur exactly once"),
            { ExitCode: 0 } => new("completed", outcome.Output, 0, null),
            _ => new("failed", outcome.Output, outcome.ExitCode, $"exit code {outcome.ExitCode}")
        };
    }

    private async Task<bool> CleanupAsync()
    {
        try
        {
            await killWorkload();
            return true;
        }
        catch (Exception)
        {
            _poisoned = true;
            return false;
        }
    }

    private void Record(string tool, string argumentsSha256, HostToolResult result, DateTimeOffset started) =>
        evidence.AppendLine("tools.jsonl", new JsonObject
        {
            ["time"] = started,
            ["tool"] = tool,
            ["argsSha256"] = argumentsSha256,
            ["status"] = result.Status,
            ["reason"] = result.Reason,
            ["exitCode"] = result.ExitCode,
            ["outputBytes"] = Encoding.UTF8.GetByteCount(result.Output),
            ["durationMs"] = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds
        }.ToJsonString());

    private static bool IsArgument(string? value, bool allowEmpty) =>
        value is not null && (allowEmpty || value.Length > 0) && value.Length <= MaxArgumentLength && !value.Contains('\0');

    /// <summary>Resolves a model path against <c>/workspace</c>; null when it escapes or is malformed.</summary>
    internal static string? ResolvePath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > MaxArgumentLength || path.Any(char.IsControl))
        {
            return null;
        }

        string full = path.StartsWith('/') ? path : $"{PermissionPolicy.Workspace}/{path}";
        return PermissionPolicy.IsInsideWorkspace(full) ? full : null;
    }
}
