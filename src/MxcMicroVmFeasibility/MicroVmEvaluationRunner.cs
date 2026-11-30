using System.Diagnostics;
using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Mxc.Sdk.V1;
using WslContainerFeasibility;
using Dev = Microsoft.Mxc.Sdk.V1.Dev;

namespace MxcMicroVmFeasibility;

/// <summary>Runs the synthetic protected Evaluation in an MXC MicroVM, without any fallback.</summary>
internal sealed class MicroVmEvaluationRunner
{
    internal const string ContractVersion = "1.1.0-alpha";
    internal const string StateDirectory = "/run/comparemodels-evaluation";
    private const string TrustedScriptVariable = "COMPAREMODELS_TRUSTED_SCRIPT";
    private const int MemoryMib = 512;
    private const int GuestOutputLimit = 256 * 1024;
    private const int ArchiveLimit = 1024 * 1024;
    private static readonly Dev.JsonOptions Experimental = new() { Experimental = true };
    private static readonly TimeSpan LifecycleLimit = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TrustedExecLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DefaultEvaluationLimit = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan KillGrace = TimeSpan.FromSeconds(15);

    internal static readonly string[] DropArguments =
    [
        "/usr/bin/setpriv", "--reuid=65534", "--regid=65534", "--clear-groups",
        "--inh-caps=-all", "--ambient-caps=-all", "--bounding-set=-all", "--no-new-privs"
    ];

    internal async Task<MicroVmEvaluationResult> RunAsync(
        MicroVmEvaluationOptions options, bool acceptRequiredTelemetry, CancellationToken cancellationToken = default)
    {
        string runId = $"mxc-microvm-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..48];
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var evidence = new MicroVmEvaluationEvidence
        {
            RunId = runId,
            StartedUtc = DateTimeOffset.UtcNow,
            Windows = Environment.OSVersion.VersionString,
            DotNet = Environment.Version.ToString(),
            ManagedSdk = typeof(MxcPlatform).Assembly.GetName().Version?.ToString() ?? "unknown",
            ImageReference = WslProtectedEvaluationRunner.EvaluationImage,
            Sample = options.Sample,
            Control = options.Control,
            RequiredTelemetryAccepted = acceptRequiredTelemetry
        };

        if (!acceptRequiredTelemetry)
        {
            return await FinishAsync(evidence, localAppData, EvaluationOutcome.Blocked,
                "Required MXC telemetry was not accepted; no MXC operation was started.");
        }

        var bundle = NvxBundle.Verify(NvxBundle.DefaultDirectory);
        evidence.Bundle = bundle;
        if (!bundle.Verified)
        {
            return await FinishAsync(evidence, localAppData, EvaluationOutcome.Blocked,
                "The staged NVX bundle did not match its SHA256SUMS or pins.");
        }

        try
        {
            evidence.NativeVersion = MxcPlatform.NativeVersion;
            evidence.TelemetryConsent = MxcTelemetry.GetConsent().ToString();
            evidence.TelemetryPolicy = MxcTelemetry.GetPolicy().ToString();
            var support = MxcPlatform.GetPlatformSupport();
            evidence.PlatformSupport = $"{support.IsSupported}: {support.Reason}; methods={string.Join(',', support.AvailableMethods)}";
            if (!support.AvailableMethods.Contains(ContainmentBackend.MicroVm))
            {
                return await FinishAsync(evidence, localAppData, EvaluationOutcome.Blocked,
                    "MXC does not report the MicroVM backend as available; no fallback was attempted.");
            }
        }
        catch (Exception exception) when (exception is MxcException or DllNotFoundException or EntryPointNotFoundException)
        {
            evidence.Errors.Add(Describe("platform", exception));
            return await FinishAsync(evidence, localAppData, EvaluationOutcome.Blocked,
                "The MXC native runtime could not report MicroVM support.");
        }

        string canaryName = $"COMPAREMODELS_CREDENTIAL_CANARY_{Guid.NewGuid():N}"[..48];
        Environment.SetEnvironmentVariable(canaryName, "synthetic-not-a-secret");
        HashSet<int> openVmmBefore = OpenVmmProcessIds();
        string? sandboxId = null;
        string? archivePath = null;
        EvaluationOutcome outcome = EvaluationOutcome.InfrastructureFailure;
        string summary = "The Evaluation did not complete.";
        try
        {
            string provision = await LifecycleAsync("provision",
                () => Dev.MxcLifecycle.ProvisionContainerJson(ProvisionRequest(), Experimental), evidence);
            sandboxId = ReadSandboxId(provision);
            await LifecycleAsync("start",
                () => Dev.MxcLifecycle.StartContainerJson(AddressedRequest("start", sandboxId), Experimental), evidence);
            evidence.OpenVmmProcessesWhileRunning = OpenVmmProcessIds().Except(openVmmBefore).Count();

            string check = Unix(WslProtectedEvaluationRunner.CheckScript);
            string sample = WslProtectedEvaluationRunner.CreateSample(
                new(options.Sample, SubjectExit126: options.Control == EvaluationControl.SubjectExit126,
                    LongRunning: options.Control is EvaluationControl.Timeout or EvaluationControl.Cancel), runId);
            var setup = await TrustedExecAsync(sandboxId,
                CreateSetupScript(sample, check, canaryName, options.Control == EvaluationControl.MissingCheck), evidence, "setup");
            evidence.SetupOutput = setup;
            bool boundary = HasLine(setup, "MXC_BOUNDARY_READY");

            ExecutionEnd end = ExecutionEnd.NotRun;
            if (boundary)
            {
                var limit = options.EvaluationLimit ?? DefaultEvaluationLimit;
                using var cancelAfter = options.Control == EvaluationControl.Cancel
                    ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                    : null;
                cancelAfter?.CancelAfter(TimeSpan.FromSeconds(3));
                end = await EvaluateAsync(sandboxId, limit, cancelAfter?.Token ?? cancellationToken, evidence);
            }

            if (boundary)
            {
                evidence.CollectOutput = await TrustedExecAsync(sandboxId, CreateCollectScript(runId), evidence, "collect");
                evidence.SampleDescendantAfterEvaluator = HasPrefix(evidence.CollectOutput, "SAMPLE_DESCENDANT_PRESENT=");
                if (!HasLine(evidence.CollectOutput, "MXC_DESCENDANT_SCAN_COMPLETE"))
                {
                    evidence.Errors.Add("collect: The descendant scan did not complete.");
                }
                evidence.CheckLog = DecodeCheckLog(evidence.CollectOutput);
                if (evidence.CheckLog is null)
                {
                    evidence.Errors.Add("collect: The check log is missing or malformed.");
                }
                archivePath = await CaptureAsync(sandboxId, runId, localAppData, evidence);
            }

            outcome = Classify(boundary, end, evidence.CollectOutput ?? string.Empty,
                archivePath is not null && evidence.CheckLog is not null);
            summary = Summarize(outcome, setup);
        }
        catch (MxcException exception)
        {
            evidence.Errors.Add(Describe("lifecycle", exception));
            (outcome, summary) = exception.Code is ErrorCode.BackendUnavailable or ErrorCode.UnsupportedContainment
                or ErrorCode.PolicyValidation or ErrorCode.MalformedRequest
                ? (EvaluationOutcome.Blocked, $"MXC rejected or could not provide the MicroVM ({exception.Code}).")
                : (EvaluationOutcome.InfrastructureFailure, $"An MXC lifecycle operation failed ({exception.Code}).");
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or JsonException or InvalidDataException)
        {
            evidence.Errors.Add(Describe("runner", exception));
            outcome = EvaluationOutcome.InfrastructureFailure;
            summary = exception.Message;
        }
        finally
        {
            Task[] settled = await SettleOverrunAsync(evidence, sandboxId, afterCleanup: false);
            if (sandboxId is null)
            {
                // Only provision can overrun before an ID is known; adopt a late ID so the VM is still deprovisioned.
                sandboxId = settled.OfType<Task<string>>().Where(task => task.IsCompletedSuccessfully)
                    .Select(task => TryReadSandboxId(task.Result)).FirstOrDefault(id => id is not null);
            }
            if (sandboxId is not null)
            {
                await CleanupAsync(sandboxId, evidence);
                await SettleOverrunAsync(evidence, sandboxId, afterCleanup: true);
            }
            evidence.OpenVmmProcessesAfterCleanup = OpenVmmProcessIds().Except(openVmmBefore).Count();
            if (evidence.OpenVmmProcessesAfterCleanup != 0)
            {
                evidence.CleanupErrors.Add("An openvmm process started by this run was still present after deprovision.");
            }
            Environment.SetEnvironmentVariable(canaryName, null);
        }

        if (evidence.CleanupErrors.Count != 0 && outcome == EvaluationOutcome.Passed)
        {
            outcome = EvaluationOutcome.InfrastructureFailure;
            summary = "The check passed, but MicroVM cleanup was not verified.";
        }
        evidence.ProjectArchivePath = archivePath;
        return await FinishAsync(evidence, localAppData, outcome, summary, archivePath);
    }

    private static async Task<ExecutionEnd> EvaluateAsync(
        string sandboxId, TimeSpan limit, CancellationToken cancellationToken, MicroVmEvaluationEvidence evidence)
    {
        string request = ExecRequest(sandboxId,
            $"/bin/sh {StateDirectory}/evaluate.sh", (uint)limit.TotalMilliseconds);
        var started = Stopwatch.StartNew();
        using var process = await BoundedAsync(
            () => Dev.MxcLifecycle.SpawnInContainerJsonAsync(request, Experimental, CancellationToken.None), LifecycleLimit,
            evidence.Overrun);
        using var deadline = new CancellationTokenSource(limit + KillGrace);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        try
        {
            // evaluate.sh redirects all output into root-only guest files, so nothing unbounded reaches the host.
            var wait = await process.WaitAsync(linked.Token);
            evidence.EvaluatorExitCode = wait.ExitCode;
            evidence.EvaluatorSeconds = started.Elapsed.TotalSeconds;
            return wait.TimedOut ? ExecutionEnd.TimedOut : ExecutionEnd.Exited;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            bool cancelled = cancellationToken.IsCancellationRequested;
            evidence.EvaluatorKilledByHost = true;
            try
            {
                process.Kill();
                await process.WaitAsync(CancellationToken.None).WaitAsync(KillGrace);
            }
            catch (Exception exception) when (exception is MxcException or TimeoutException or InvalidOperationException)
            {
                evidence.Errors.Add(Describe("kill", exception));
            }
            evidence.EvaluatorSeconds = started.Elapsed.TotalSeconds;
            return cancelled ? ExecutionEnd.Cancelled : ExecutionEnd.TimedOut;
        }
    }

    private static async Task<string> TrustedExecAsync(
        string sandboxId, string script, MicroVmEvaluationEvidence evidence, string step)
    {
        string command = TrustedCommand();
        var started = Stopwatch.StartNew();
        var result = await BoundedAsync(
            () => Dev.MxcLifecycle.RunInContainerJsonAsync(
                ExecRequest(sandboxId, command, (uint)TrustedExecLimit.TotalMilliseconds, script), Experimental, CancellationToken.None),
            TrustedExecLimit + KillGrace, evidence.Overrun);
        evidence.Steps.Add($"{step}: outputPipelineExit={result.ExitCode} timedOut={result.TimedOut} seconds={started.Elapsed.TotalSeconds:F1}");
        if (result.TimedOut)
        {
            throw new IOException($"The trusted {step} execution timed out.");
        }
        if (result.Stdout.Length > GuestOutputLimit * 2)
        {
            throw new IOException($"The trusted {step} output exceeded its bound.");
        }
        return result.Stdout;
    }

    private static async Task<string?> CaptureAsync(
        string sandboxId, string runId, string localAppData, MicroVmEvaluationEvidence evidence)
    {
        string command = $"/bin/tar -C / -cf - workspace | /usr/bin/head -c {ArchiveLimit + 1} | /usr/bin/base64 -w0";
        var result = await BoundedAsync(
            () => Dev.MxcLifecycle.RunInContainerJsonAsync(
                ExecRequest(sandboxId, command, (uint)TrustedExecLimit.TotalMilliseconds), Experimental, CancellationToken.None),
            TrustedExecLimit + KillGrace, evidence.Overrun);
        try
        {
            byte[] archive = Convert.FromBase64String(result.Stdout.Trim());
            ValidateArchive(archive);
            string directory = Path.Combine(localAppData, "compareModels", "Feasibility", "MxcMicroVm", runId);
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "workspace.tar");
            await File.WriteAllBytesAsync(path, archive);
            evidence.ProjectArchiveSha256 = Convert.ToHexStringLower(SHA256.HashData(archive));
            return path;
        }
        catch (Exception exception) when (exception is FormatException or IOException or InvalidDataException)
        {
            evidence.Errors.Add(Describe("capture", exception));
            return null;
        }
    }

    private static async Task CleanupAsync(string sandboxId, MicroVmEvaluationEvidence evidence)
    {
        foreach (string phase in new[] { "stop", "deprovision" })
        {
            try
            {
                await LifecycleAsync(phase, () => phase == "stop"
                    ? Dev.MxcLifecycle.StopContainerJson(AddressedRequest(phase, sandboxId), Experimental)
                    : Dev.MxcLifecycle.DeprovisionContainerJson(AddressedRequest(phase, sandboxId), Experimental), evidence);
            }
            catch (Exception exception)
            {
                // MxcException.Details may hold a sensitive recovery ID, so only the code and operation are kept.
                evidence.CleanupErrors.Add(Describe(phase, exception));
            }
        }

        if (evidence.CleanupErrors.Count != 0)
        {
            // Probing a sandbox that may not have been deprovisioned could restart it.
            return;
        }

        try
        {
            await LifecycleAsync("stale-start",
                () => Dev.MxcLifecycle.StartContainerJson(AddressedRequest("start", sandboxId), Experimental), evidence);
            evidence.CleanupErrors.Add("The deprovisioned sandbox ID could still be started.");
            foreach (string phase in new[] { "stop", "deprovision" })
            {
                try
                {
                    await LifecycleAsync($"stale-{phase}", () => phase == "stop"
                        ? Dev.MxcLifecycle.StopContainerJson(AddressedRequest(phase, sandboxId), Experimental)
                        : Dev.MxcLifecycle.DeprovisionContainerJson(AddressedRequest(phase, sandboxId), Experimental), evidence);
                }
                catch (Exception exception)
                {
                    evidence.CleanupErrors.Add(Describe($"stale-{phase}", exception));
                }
            }
        }
        catch (MxcException exception) when (exception.Code == ErrorCode.StaleId)
        {
            evidence.StaleIdRejection = exception.Code.ToString();
        }
        catch (MxcException exception)
        {
            evidence.CleanupErrors.Add(Describe("stale-start", exception));
        }
        catch (TimeoutException exception)
        {
            evidence.CleanupErrors.Add(Describe("stale-start", exception));
        }
    }

    private static async Task<Task[]> SettleOverrunAsync(MicroVmEvaluationEvidence evidence, string? sandboxId, bool afterCleanup)
    {
        Task[] pending = [.. evidence.Overrun];
        evidence.Overrun.Clear();
        foreach (Task task in pending)
        {
            try
            {
                await task.WaitAsync(LifecycleLimit);
            }
            catch (Exception exception) when (exception is not TimeoutException)
            {
            }
            catch (TimeoutException)
            {
                evidence.CleanupErrors.Add("An MXC operation was still running after cleanup waited for it.");
                // Evidence is already saved by then, so the late handler records into a detached copy.
                _ = task.ContinueWith(late => ReleaseLateResultAsync(late, sandboxId, new MicroVmEvaluationEvidence()),
                    CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
                continue;
            }

            if (task is Task<MxcProcess> { IsCompletedSuccessfully: true } || (afterCleanup && task.IsCompletedSuccessfully))
            {
                await ReleaseLateResultAsync(task, sandboxId, evidence);
            }
        }
        return pending;
    }

    // Best effort: a late provision, start or spawn result is released if the host process is still alive.
    private static async Task ReleaseLateResultAsync(Task task, string? sandboxId, MicroVmEvaluationEvidence evidence)
    {
        if (task is Task<MxcProcess> { IsCompletedSuccessfully: true } spawned)
        {
            try
            {
                await BoundedAsync(() => { spawned.Result.Kill(); return Task.FromResult(true); }, KillGrace, evidence.Overrun);
            }
            catch (Exception exception) when (exception is MxcException or InvalidOperationException or TimeoutException)
            {
                evidence.CleanupErrors.Add(Describe("late-kill", exception));
            }
            finally
            {
                spawned.Result.Dispose();
            }
        }
        else if (task is Task<string> { IsCompletedSuccessfully: true } lifecycle
            && (TryReadSandboxId(lifecycle.Result) ?? sandboxId) is { } id)
        {
            foreach (string phase in new[] { "stop", "deprovision" })
            {
                try
                {
                    await LifecycleAsync($"late-{phase}", () => phase == "stop"
                        ? Dev.MxcLifecycle.StopContainerJson(AddressedRequest(phase, id), Experimental)
                        : Dev.MxcLifecycle.DeprovisionContainerJson(AddressedRequest(phase, id), Experimental), evidence);
                }
                catch (Exception exception) when (exception is MxcException or TimeoutException)
                {
                    evidence.CleanupErrors.Add(Describe($"late-{phase}", exception));
                }
            }
        }
    }

    // The script is never staged in a file the sample could pre-create or modify.
    internal static string TrustedCommand() =>
        $"/bin/sh -c \"$(/usr/bin/printf '%s' \"${TrustedScriptVariable}\" | /usr/bin/base64 -d)\""
        + $" 2>&1 </dev/null | /usr/bin/head -c {GuestOutputLimit}";

    internal static string? TryReadSandboxId(string response)
    {
        try { return ReadSandboxId(response); }
        catch (Exception exception) when (exception is JsonException or InvalidDataException) { return null; }
    }

    private static async Task<string> LifecycleAsync(string phase, Func<string> operation, MicroVmEvaluationEvidence evidence)
    {
        var started = Stopwatch.StartNew();
        string response = await BoundedAsync(() => Task.FromResult(operation()), LifecycleLimit, evidence.Overrun);
        evidence.Steps.Add($"{phase}: seconds={started.Elapsed.TotalSeconds:F1}");
        return response;
    }

    internal static string ProvisionRequest() => new JsonObject
    {
        ["version"] = ContractVersion,
        ["phase"] = "provision",
        ["containment"] = "microvm",
        ["microvm"] = new JsonObject
        {
            ["image"] = WslProtectedEvaluationRunner.EvaluationImage,
            ["provision"] = new JsonObject { ["memoryMib"] = MemoryMib }
        },
        ["network"] = new JsonObject
        {
            ["egress"] = new JsonObject { ["default"] = "deny" },
            ["ingress"] = new JsonObject { ["default"] = "deny", ["hostLoopback"] = "deny" }
        }
    }.ToJsonString();

    internal static string AddressedRequest(string phase, string sandboxId) => new JsonObject
    {
        ["version"] = ContractVersion,
        ["phase"] = phase,
        ["sandboxId"] = sandboxId
    }.ToJsonString();

    internal static string ExecRequest(string sandboxId, string commandLine, uint timeoutMs, string? trustedScript = null)
    {
        var process = new JsonObject { ["commandLine"] = commandLine, ["timeout"] = timeoutMs };
        if (trustedScript is not null)
        {
            process["inheritDefaultEnv"] = true;
            process["env"] = new JsonArray($"{TrustedScriptVariable}={Base64(trustedScript)}");
        }
        return new JsonObject
        {
            ["version"] = ContractVersion,
            ["phase"] = "exec",
            ["sandboxId"] = sandboxId,
            ["process"] = process
        }.ToJsonString();
    }

    internal static string ReadSandboxId(string response)
    {
        using var json = JsonDocument.Parse(response);
        if (json.RootElement.ValueKind == JsonValueKind.Object
            && json.RootElement.TryGetProperty("result", out var result)
            && result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("sandboxId", out var id)
            && id.ValueKind == JsonValueKind.String
            && id.GetString() is { Length: > 0 } value)
        {
            return value;
        }
        throw new InvalidDataException("The provision response did not contain a sandbox ID.");
    }

    internal static string CreateSetupScript(string sample, string check, string canaryName, bool missingCheck)
    {
        string drop = string.Join(' ', DropArguments);
        string integrity = $$"""
            #!/bin/sh
            [ "$(/usr/bin/stat -c '%u:%a' /opt/comparemodels-evaluation)" = '0:555' ] &&
            [ "$(/usr/bin/stat -c '%u:%a' /opt/comparemodels-evaluation/check.sh)" = '0:555' ] &&
            [ "$(/usr/bin/stat -c '%u:%a' {{StateDirectory}})" = '0:700' ] &&
            [ "$(/usr/bin/stat -c '%u:%a' {{StateDirectory}}/expected)" = '0:444' ] &&
            [ ! -L /opt/comparemodels-evaluation ] && [ ! -L /opt/comparemodels-evaluation/check.sh ] &&
            [ ! -L {{StateDirectory}} ] && [ ! -L {{StateDirectory}}/expected ] &&
            [ "$(/usr/bin/sha256sum /opt/comparemodels-evaluation/check.sh | /usr/bin/cut -d ' ' -f 1)" = '{{Hash(check)}}' ] &&
            [ "$(/usr/bin/sha256sum {{StateDirectory}}/expected | /usr/bin/cut -d ' ' -f 1)" = '{{Hash("42\n")}}' ]
            """;
        string checkPath = missingCheck
            ? "/opt/comparemodels-evaluation/missing-check"
            : "/opt/comparemodels-evaluation/check.sh";
        string evaluate = $$"""
            #!/bin/sh
            exec >{{StateDirectory}}/evaluate.log 2>&1 </dev/null
            check={{checkPath}}
            if [ ! -f "$check" ] || [ ! -x "$check" ] || [ -L "$check" ]; then
                printf 'MXC_CHECK_UNRUNNABLE\n' > {{StateDirectory}}/status
                exit 0
            fi
            "$check" > {{StateDirectory}}/check.log 2>&1
            printf 'MXC_CHECK_END=%s\n' "$?" > {{StateDirectory}}/status
            """;
        return Unix($$"""
            set -eu
            [ "$(/usr/bin/id -u)" = 0 ] || { printf 'GUEST_EXEC_NOT_ROOT\n'; exit 70; }
            /usr/bin/id
            /bin/uname -a
            /bin/cat /proc/self/mountinfo
            interfaces="$(/bin/ls /sys/class/net | /usr/bin/tr '\n' ' ')"
            printf 'INTERFACES=%s\n' "$interfaces"
            [ "$interfaces" = 'lo ' ] || { printf 'EXTERNAL_INTERFACE_PRESENT\n'; exit 70; }
            printf 'NETWORK_NONE_VERIFIED\n'
            if /bin/grep -Eq ' - (9p|virtiofs|fuse[^ ]*|cifs|smb3|nfs4?|vboxsf|drvfs) ' /proc/self/mountinfo; then
                printf 'HOST_SHARE_PRESENT\n'; exit 70
            fi
            printf 'HOST_SHARES_ABSENT\n'
            if /usr/bin/env | /bin/grep -q '^{{canaryName}}='; then printf 'CREDENTIAL_CANARY_PRESENT\n'; exit 70; fi
            printf 'CREDENTIAL_CANARY_ABSENT\n'
            /bin/mkdir /workspace /workspace/tests
            /usr/bin/printf '%s' '{{Base64(Unix(sample))}}' | /usr/bin/base64 -d > /workspace/sample.sh
            printf '#!/bin/sh\nexit 1\n' > /workspace/tests/check.sh
            /bin/chown -R 65534:65534 /workspace
            /bin/chmod 0777 /workspace
            /bin/mkdir -p /opt/comparemodels-evaluation {{StateDirectory}}
            /bin/chmod 0700 {{StateDirectory}}
            /usr/bin/printf '%s' '{{Base64(check)}}' | /usr/bin/base64 -d > /opt/comparemodels-evaluation/check.sh
            printf '42\n' > {{StateDirectory}}/expected
            /usr/bin/printf '%s' '{{Base64(integrity)}}' | /usr/bin/base64 -d > {{StateDirectory}}/integrity.sh
            /usr/bin/printf '%s' '{{Base64(Unix(evaluate))}}' | /usr/bin/base64 -d > {{StateDirectory}}/evaluate.sh
            /bin/chmod 0555 /opt/comparemodels-evaluation /opt/comparemodels-evaluation/check.sh
            /bin/chmod 0444 {{StateDirectory}}/expected
            /bin/chmod 0500 {{StateDirectory}}/integrity.sh {{StateDirectory}}/evaluate.sh
            if {{drop}} /bin/sh -c {{Quote(Unix(WslProtectedEvaluationRunner.PrivilegeProbe) + "\n/bin/grep -q '^CapPrm:[[:space:]]*0000000000000000$' /proc/self/status")}}; then
                printf 'PRIVILEGE_DROP_VERIFIED\n'
            else
                printf 'PRIVILEGE_DROP_UNVERIFIED\n'; exit 70
            fi
            if {{drop}} /bin/sh -c {{Quote(Unix(WslProtectedEvaluationRunner.ProtectionProbe))}}; then
                printf 'CHECK_PROTECTION_VERIFIED\n'
            else
                printf 'CHECK_PROTECTION_UNVERIFIED\n'; exit 70
            fi
            if {{drop}} /bin/sh -c 'printf x > {{StateDirectory}}/status' 2>/dev/null; then
                printf 'STATUS_WRITE_SUCCEEDED\n'; exit 70
            fi
            /bin/sh {{StateDirectory}}/integrity.sh || { printf 'INTEGRITY_UNVERIFIED\n'; exit 70; }
            printf 'MXC_BOUNDARY_READY\n'
            """);
    }

    internal static string CreateCollectScript(string runId) => Unix($$"""
        set -u
        marker='comparemodels-evaluation-child-'
        marker="${marker}{{runId}}"
        for entry in /proc/[0-9]*; do
            if ! command="$(/usr/bin/tr '\0' ' ' < "$entry/cmdline" 2>/dev/null)"; then
                [ -e "$entry" ] && { printf 'DESCENDANT_SCAN_UNVERIFIED\n'; exit 1; }
                continue
            fi
            case "$command" in *"$marker"*) printf 'SAMPLE_DESCENDANT_PRESENT=%s\n' "${entry#/proc/}" ;; esac
        done
        printf 'MXC_DESCENDANT_SCAN_COMPLETE\n'
        /bin/sh {{StateDirectory}}/integrity.sh && printf 'MXC_INTEGRITY_AFTER\n'
        [ -f {{StateDirectory}}/status ] && /usr/bin/head -c 64 {{StateDirectory}}/status
        printf 'CHECK_LOG_B64=%s\n' "$(/usr/bin/head -c 65536 {{StateDirectory}}/check.log 2>/dev/null | /usr/bin/base64 -w0)"
        """);

    internal static EvaluationOutcome Classify(
        bool boundary, ExecutionEnd end, string collect, bool artifactsRetained)
    {
        if (!boundary) return EvaluationOutcome.Blocked;
        if (HasPrefix(collect, "SAMPLE_DESCENDANT_PRESENT=")) return EvaluationOutcome.InfrastructureFailure;
        if (!HasLine(collect, "MXC_DESCENDANT_SCAN_COMPLETE")) return EvaluationOutcome.InfrastructureFailure;
        if (end == ExecutionEnd.Cancelled) return EvaluationOutcome.Cancelled;
        if (end == ExecutionEnd.TimedOut) return EvaluationOutcome.TimedOut;
        if (!HasLine(collect, "MXC_INTEGRITY_AFTER")) return EvaluationOutcome.Blocked;
        if (HasLine(collect, "MXC_CHECK_UNRUNNABLE")) return EvaluationOutcome.Unrunnable;
        return (HasLine(collect, "MXC_CHECK_END=0"), HasLine(collect, "MXC_CHECK_END=1")) switch
        {
            (true, false) when artifactsRetained => EvaluationOutcome.Passed,
            (true, false) => EvaluationOutcome.InfrastructureFailure,
            (false, true) => EvaluationOutcome.Failed,
            _ => EvaluationOutcome.InfrastructureFailure
        };
    }

    internal static void ValidateArchive(byte[] archive)
    {
        if (archive.Length == 0 || archive.Length > ArchiveLimit)
            throw new IOException("The project archive is empty or exceeds its size limit.");
        using var stream = new MemoryStream(archive, writable: false);
        using var reader = new TarReader(stream);
        int count = 0;
        long total = 0;
        bool rootFound = false, sampleFound = false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        TarEntry? entry;
        while ((entry = reader.GetNextEntry()) is not null)
        {
            string name = entry.Name.TrimEnd('/');
            string[] segments = name.Split('/');
            if (++count > 1000 || name.Length is 0 or > 512 || name.Contains('\\') || segments[0] != "workspace"
                || segments.Any(segment => segment is "" or "." or "..") || !names.Add(name))
                throw new IOException("The project archive has an unsafe or duplicate entry path.");
            if (entry.EntryType is not (TarEntryType.Directory or TarEntryType.RegularFile
                or TarEntryType.V7RegularFile or TarEntryType.SymbolicLink))
                throw new IOException("The project archive contains an unsupported entry type.");
            total += entry.Length;
            if (total > ArchiveLimit) throw new IOException("The project archive contents exceed their size limit.");
            rootFound |= name == "workspace" && entry.EntryType == TarEntryType.Directory;
            sampleFound |= name == "workspace/sample.sh"
                && entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile;
        }
        if (!rootFound || !sampleFound) throw new IOException("The project archive is missing its workspace or sample.");
    }

    internal static string? DecodeCheckLog(string collect)
    {
        string? line = collect.Split('\n').FirstOrDefault(l => l.StartsWith("CHECK_LOG_B64=", StringComparison.Ordinal));
        if (line is null) return null;
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(line["CHECK_LOG_B64=".Length..].Trim())); }
        catch (FormatException) { return null; }
    }

    private static string Summarize(EvaluationOutcome outcome, string setup) => outcome switch
    {
        EvaluationOutcome.Passed => "The protected check passed inside the MicroVM.",
        EvaluationOutcome.Failed => "The protected check failed inside the MicroVM.",
        EvaluationOutcome.Unrunnable => "The protected check could not be started.",
        EvaluationOutcome.TimedOut => "The Evaluation exceeded its time limit.",
        EvaluationOutcome.Cancelled => "The Evaluation was cancelled.",
        EvaluationOutcome.Blocked when !HasLine(setup, "MXC_BOUNDARY_READY") =>
            $"The MicroVM boundary was not verified ({LastMarker(setup)}).",
        EvaluationOutcome.Blocked => "The check's integrity was not verified after the Evaluation.",
        _ => "The Evaluation did not produce a trusted result."
    };

    private static string LastMarker(string setup) =>
        setup.Split('\n').Select(line => line.Trim()).LastOrDefault(line =>
            line.Length > 0 && line.All(c => char.IsAsciiLetterUpper(c) || c == '_')) ?? "no marker";

    private static async Task<MicroVmEvaluationResult> FinishAsync(
        MicroVmEvaluationEvidence evidence, string localAppData, EvaluationOutcome outcome, string summary,
        string? archivePath = null)
    {
        evidence.Outcome = outcome;
        evidence.Summary = summary;
        evidence.CompletedUtc = DateTimeOffset.UtcNow;
        string path = await WslFixtureRunner.SaveEvidenceAsync(localAppData, evidence.RunId, evidence);
        return new(outcome, summary, path, archivePath);
    }

    internal static async Task<T> BoundedAsync<T>(Func<Task<T>> operation, TimeSpan limit, List<Task>? overrun = null)
    {
        Task<T> pending = Task.Run(operation);
        _ = pending.ContinueWith(static task => _ = task.Exception,
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        try
        {
            return await pending.WaitAsync(limit);
        }
        catch (TimeoutException)
        {
            // The native operation keeps running; cleanup must wait for it and release anything it creates.
            overrun?.Add(pending);
            throw;
        }
    }

    private static HashSet<int> OpenVmmProcessIds()
    {
        var processes = Process.GetProcessesByName("openvmm");
        try { return processes.Select(process => process.Id).ToHashSet(); }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private static string Describe(string operation, Exception exception) => exception is MxcException mxc
        ? $"{operation}: {mxc.Code} during {mxc.Operation}"
        : $"{operation}: {exception.GetType().Name}: {exception.Message}";

    internal static bool HasLine(string output, string line) =>
        output.Split('\n').Any(candidate => candidate.TrimEnd('\r') == line);

    private static bool HasPrefix(string? output, string prefix) =>
        output?.Split('\n').Any(candidate => candidate.StartsWith(prefix, StringComparison.Ordinal)) == true;

    private static string Unix(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(Unix(text)));

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Unix(text))));

    private static string Quote(string value) => $"'{value.Replace("'", "'\"'\"'", StringComparison.Ordinal)}'";
}

internal enum ExecutionEnd { NotRun, Exited, TimedOut, Cancelled }

internal enum EvaluationControl { None, MissingCheck, SubjectExit126, Timeout, Cancel }

internal sealed record MicroVmEvaluationOptions(
    EvaluationSample Sample, EvaluationControl Control = EvaluationControl.None, TimeSpan? EvaluationLimit = null);

internal sealed record MicroVmEvaluationResult(
    EvaluationOutcome Outcome, string Summary, string EvidencePath, string? ProjectArchivePath);

internal sealed class MicroVmEvaluationEvidence
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal List<Task> Overrun { get; } = [];
    public string RunId { get; init; } = string.Empty;
    public DateTimeOffset StartedUtc { get; init; }
    public DateTimeOffset CompletedUtc { get; set; }
    public string Windows { get; init; } = string.Empty;
    public string DotNet { get; init; } = string.Empty;
    public string ManagedSdk { get; init; } = string.Empty;
    public string? NativeVersion { get; set; }
    public string ImageReference { get; init; } = string.Empty;
    public EvaluationSample Sample { get; init; }
    public EvaluationControl Control { get; init; }
    public bool RequiredTelemetryAccepted { get; init; }
    public string? TelemetryConsent { get; set; }
    public string? TelemetryPolicy { get; set; }
    public BundleVerification? Bundle { get; set; }
    public string? PlatformSupport { get; set; }
    public int OpenVmmProcessesWhileRunning { get; set; }
    public int OpenVmmProcessesAfterCleanup { get; set; }
    public string? SetupOutput { get; set; }
    public int? EvaluatorExitCode { get; set; }
    public bool EvaluatorKilledByHost { get; set; }
    public double? EvaluatorSeconds { get; set; }
    public string? CollectOutput { get; set; }
    public string? CheckLog { get; set; }
    public bool SampleDescendantAfterEvaluator { get; set; }
    public string? ProjectArchivePath { get; set; }
    public string? ProjectArchiveSha256 { get; set; }
    public string? StaleIdRejection { get; set; }
    public EvaluationOutcome Outcome { get; set; }
    public string Summary { get; set; } = string.Empty;
    public List<string> Steps { get; } = [];
    public List<string> Errors { get; } = [];
    public List<string> CleanupErrors { get; } = [];
}
