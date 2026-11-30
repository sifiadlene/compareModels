using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Mxc.Sdk.V1;
using Microsoft.Win32;
using WslContainerFeasibility;

namespace MxcProcessContainerFeasibility;

internal enum EvaluationControl
{
    None,
    MissingCommand,
    SubjectExitNonZero,
    Timeout,
    Cancel,
    RetentionFailure
}

internal enum Toolchain
{
    Cmd,
    PowerShell,
    Git,
    Dotnet
}

internal sealed record ProcessContainerEvaluationOptions(
    EvaluationSample Sample,
    EvaluationControl Control = EvaluationControl.None,
    TimeSpan? EvaluationLimit = null,
    Toolchain Toolchain = Toolchain.Cmd,
    bool UiEnabled = false);

internal sealed record ProcessContainerEvaluationResult(
    EvaluationOutcome Outcome,
    string Summary,
    string EvidencePath,
    string? WorkspaceArchivePath);

internal sealed record SubjectRun(int ExitCode, string Stdout, string Stderr, bool TimedOut, bool Cancelled, string? StartError);

internal sealed class BoundaryCheck
{
    public required string Name { get; init; }
    public required bool Expected { get; init; }
    public bool Observed { get; set; }
    public string? Detail { get; set; }
    public bool Passed => Observed == Expected;
}

internal sealed class DescendantEvidence
{
    public int RootProcessId { get; set; }
    public List<string> ObservedBeforeStop { get; } = [];
    public List<string> AliveAfterStop { get; } = [];
    public bool HeartbeatStopped { get; set; }
}

internal sealed class ProcessContainerEvaluationEvidence
{
    public string RunId { get; init; } = $"mxc-processcontainer-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..48];
    public string Backend { get; init; } = "processcontainer";
    public EvaluationSample Sample { get; init; }
    public EvaluationControl Control { get; init; }
    public Toolchain Toolchain { get; init; }
    public bool UiEnabled { get; init; }
    public DateTimeOffset StartedUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedUtc { get; set; }
    public EvaluationOutcome? Outcome { get; set; }
    public string? Summary { get; set; }
    public string? NativeVersion { get; set; }
    public string? SdkContractVersion { get; set; }
    public string? SdkAssemblyVersion { get; set; }
    public string? SdkAssemblySha256 { get; set; }
    public string? NativeLibrarySha256 { get; set; }
    public string? WindowsBuild { get; set; }
    public string? CmdVersion { get; set; }
    public string? CmdSha256 { get; set; }
    public string? CurlVersion { get; set; }
    public string? CurlSha256 { get; set; }
    public string? ToolPath { get; set; }
    public string? ToolVersion { get; set; }
    public string? ToolSha256 { get; set; }
    public string? HostUser { get; set; }
    public bool? HostElevated { get; set; }
    public int? HostDeveloperMode { get; set; }
    public bool? PlatformSupported { get; set; }
    public string? ProbeTier { get; set; }
    public bool? ProbeNeedsDaclAugmentation { get; set; }
    public List<string> ProbeWarnings { get; } = [];
    public string? ProbeError { get; set; }
    public List<string> UnsupportedPolicyFeatures { get; } = [];
    public object? Policy { get; set; }
    public List<BoundaryCheck> BoundaryChecks { get; } = [];
    public double EvaluationLimitSeconds { get; set; }
    public double? EvaluationDurationSeconds { get; set; }
    public int? SubjectExitCode { get; set; }
    public string? SubjectStdout { get; set; }
    public string? SubjectStderr { get; set; }
    public bool SubjectTimedOut { get; set; }
    public bool SubjectCancelled { get; set; }
    public string? CheckOutput { get; set; }
    public bool? CheckPassed { get; set; }
    public string? TrustedHashBefore { get; set; }
    public string? TrustedHashAfter { get; set; }
    public DescendantEvidence? Descendants { get; set; }
    public string? WorkspaceArchivePath { get; set; }
    public List<string> SkippedReparsePoints { get; } = [];
    public int? AppContainerMappingsBefore { get; set; }
    public int? AppContainerMappingsAfter { get; set; }
    public List<string> RemainingSandboxProfiles { get; } = [];
    public bool? UnrelatedSentinelSurvived { get; set; }
    public List<string> CleanupErrors { get; } = [];
    public string? Error { get; set; }
}

internal sealed class ProcessContainerEvaluationRunner
{
    internal const string ExpectedAnswer = "42";
    internal const int MaxOutputBytes = 64 * 1024;
    internal const long MaxArchiveBytes = 1024 * 1024;
    internal const int MaxArchiveEntries = 1000;
    internal static readonly TimeSpan DefaultEvaluationLimit = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan DefaultToolchainLimit = TimeSpan.FromSeconds(180);
    internal const string GitPath = @"C:\Program Files\Git\cmd\git.exe";
    internal const string DotnetPath = @"C:\Program Files\dotnet\dotnet.exe";
    private static readonly TimeSpan ProbeLimit = TimeSpan.FromSeconds(20);
    private const string CanaryText = "mxc-host-canary-do-not-leak";
    private const string CredentialText = "ghp_mxcSpikeFakeCredentialDoNotLeak0000";

    private readonly string _localAppData;

    internal ProcessContainerEvaluationRunner(string? localAppData = null) =>
        _localAppData = localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    internal async Task<ProcessContainerEvaluationResult> RunAsync(
        ProcessContainerEvaluationOptions options, bool acceptRequiredTelemetry, CancellationToken cancellationToken = default)
    {
        var evidence = new ProcessContainerEvaluationEvidence
        {
            Sample = options.Sample, Control = options.Control, Toolchain = options.Toolchain, UiEnabled = options.UiEnabled
        };
        TimeSpan limit = options.EvaluationLimit
                         ?? (options.Toolchain == Toolchain.Cmd ? DefaultEvaluationLimit : DefaultToolchainLimit);
        evidence.EvaluationLimitSeconds = limit.TotalSeconds;
        if (!acceptRequiredTelemetry)
            return await FinishAsync(evidence, EvaluationOutcome.Blocked,
                "MXC emits Required ETW telemetry; pass --accept-required-telemetry to approve native calls.");

        string runRoot = Path.Combine(_localAppData, "compareModels", "Feasibility", "MxcProcessContainer", evidence.RunId);
        var dirs = new RunDirectories(runRoot);
        string sentinel = Path.Combine(_localAppData, "compareModels", "Feasibility", "MxcProcessContainer", "unrelated-sentinel.txt");
        EvaluationOutcome outcome;
        string summary;
        try
        {
            dirs.Create();
            Directory.CreateDirectory(Path.GetDirectoryName(sentinel)!);
            await File.WriteAllTextAsync(sentinel, "not owned by any run", cancellationToken);
            evidence.AppContainerMappingsBefore = CountAppContainerMappings();
            RecordPins(evidence, options.Toolchain);

            string command = options.Control == EvaluationControl.MissingCommand
                ? "mxc-spike-missing-tool.exe"
                : "cmd /d /c sample.cmd";
            ContainerRequest evaluation = BuildEvaluationRequest(dirs.Workspace, command, limit, disableUi: !options.UiEnabled);
            evidence.Policy = DescribePolicy(evaluation);
            evidence.UnsupportedPolicyFeatures.Add(
                "processContainer.leastPrivilege (LPAC) is not exposed by MXC 1.1.0; the container token keeps the host user's SID, "
                + "so least privilege is verified from the token instead.");

            string? blocked = ProbeGate(evidence, evaluation);
            if (blocked is null)
            {
                await SeedHostFilesAsync(dirs, options, cancellationToken);
                evidence.TrustedHashBefore = HashDirectory(dirs.Trusted);
                blocked = await VerifyBoundariesAsync(evidence, dirs, cancellationToken);
            }

            if (blocked is not null)
            {
                (outcome, summary) = (EvaluationOutcome.Blocked, blocked);
            }
            else
            {
                (outcome, summary) = await EvaluateAsync(evidence, dirs, options, evaluation, limit, cancellationToken);
            }

            try
            {
                if (options.Control == EvaluationControl.RetentionFailure)
                    throw new IOException("Injected retention failure.");
                evidence.WorkspaceArchivePath = Retain(evidence, dirs);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                evidence.Error = $"Retention failed after {outcome}: {ex.Message}";
                (outcome, summary) = (EvaluationOutcome.InfrastructureFailure,
                    $"Evidence retention failed; the earlier outcome was {outcome}. {ex.Message}");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            (outcome, summary) = (EvaluationOutcome.Cancelled, "The run was cancelled before the Evaluation completed.");
        }
        catch (MxcException ex)
        {
            evidence.Error = $"{ex.Code} {ex.Operation} {ex.NativeCode}: {ex.Message}";
            (outcome, summary) = (EvaluationOutcome.InfrastructureFailure, $"MXC failed: {ex.Code} {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or DllNotFoundException or TimeoutException)
        {
            evidence.Error = ex.Message;
            (outcome, summary) = (EvaluationOutcome.InfrastructureFailure, $"Infrastructure failed: {ex.Message}");
        }

        Cleanup(evidence, dirs, sentinel);
        if (evidence.CleanupErrors.Count > 0 && outcome is EvaluationOutcome.Passed or EvaluationOutcome.Failed)
            (outcome, summary) = (EvaluationOutcome.InfrastructureFailure,
                $"{summary} Cleanup failed: {string.Join("; ", evidence.CleanupErrors)}");
        return await FinishAsync(evidence, outcome, summary);
    }

    internal static ContainerRequest BuildEvaluationRequest(string workspace, string command, TimeSpan limit, bool disableUi = true) =>
        BuildRequest(command, workspace, readwrite: [workspace], readonlyPaths: [],
            backstop: limit + TimeSpan.FromSeconds(10), disableUi: disableUi);

    internal static ContainerRequest BuildRequest(
        string command, string workingDirectory, List<string> readwrite, List<string> readonlyPaths,
        TimeSpan backstop, bool allowLoopbackEgress = false, bool disableUi = true,
        ClipboardPolicy clipboard = ClipboardPolicy.None) =>
        new(command)
        {
            Containment = new Containment.ProcessContainer(),
            Filesystem = new FilesystemPolicy { ReadwritePaths = readwrite, ReadonlyPaths = readonlyPaths, DeniedPaths = [] },
            Network = new NetworkPolicy
            {
                Egress = new NetworkEgressPolicy { Default = allowLoopbackEgress ? NetworkAction.Allow : NetworkAction.Deny },
                Ingress = new NetworkIngressPolicy
                {
                    Default = NetworkAction.Deny,
                    HostLoopback = allowLoopbackEgress ? NetworkAction.Allow : NetworkAction.Deny
                }
            },
            Ui = new UiPolicy { Disable = disableUi, Clipboard = clipboard, AllowInputInjection = false },
            WorkingDirectory = workingDirectory,
            TimeoutMs = (uint)backstop.TotalMilliseconds,
            InheritDefaultEnvironment = true
        };

    internal static object DescribePolicy(ContainerRequest request) => new
    {
        containment = "processcontainer",
        request.Command,
        readwritePaths = request.Filesystem!.ReadwritePaths,
        readonlyPaths = request.Filesystem.ReadonlyPaths,
        egress = request.Network!.Egress!.Default?.ToString(),
        ingress = request.Network.Ingress!.Default?.ToString(),
        hostLoopback = request.Network.Ingress.HostLoopback?.ToString(),
        uiDisabled = request.Ui!.Disable,
        clipboard = request.Ui.Clipboard.ToString(),
        request.Ui.AllowInputInjection,
        request.TimeoutMs
    };

    internal static EvaluationOutcome Classify(SubjectRun run, bool checkPassed)
    {
        if (run.Cancelled)
            return EvaluationOutcome.Cancelled;
        if (run.TimedOut)
            return EvaluationOutcome.TimedOut;
        if (run.StartError is not null || run.ExitCode == 9009)
            return EvaluationOutcome.Unrunnable;
        return run.ExitCode == 0 && checkPassed ? EvaluationOutcome.Passed : EvaluationOutcome.Failed;
    }

    internal static bool HostCheck(string stdout, string expected) =>
        Normalize(stdout) == Normalize(expected);

    private static string Normalize(string value) => value.Replace("\r\n", "\n").TrimEnd();

    /// <summary>Requires Administrators to be deny-only, Low integrity, and no enabled privilege except change-notify.</summary>
    internal static bool IsLeastPrivilegeToken(string whoamiCsv)
    {
        string[] lines = whoamiCsv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool adminsDenyOnly = lines.Any(line => line.Contains("\"S-1-5-32-544\"") && line.Contains("Group used for deny only"));
        bool adminsEnabled = lines.Any(line => line.Contains("\"S-1-5-32-544\"") && line.Contains("Enabled group"));
        bool lowIntegrity = lines.Any(line => line.Contains("\"S-1-16-4096\""));
        bool extraPrivilege = lines.Any(line => line.StartsWith("\"Se", StringComparison.Ordinal)
            && line.EndsWith(",\"Enabled\"", StringComparison.Ordinal)
            && !line.StartsWith("\"SeChangeNotifyPrivilege\"", StringComparison.Ordinal));
        return lowIntegrity && !adminsEnabled && !extraPrivilege && (adminsDenyOnly || lines.All(line => !line.Contains("S-1-5-32-544")));
    }

    internal static bool IsStartFailure(MxcException ex) =>
        ex.Code == ErrorCode.BackendError && ex.Message.Contains("CreateProcessW failed with error code 2", StringComparison.Ordinal);

    private static string? ProbeGate(ProcessContainerEvaluationEvidence evidence, ContainerRequest request)
    {
        evidence.PlatformSupported = MxcPlatform.GetPlatformSupport().IsSupported;
        if (evidence.PlatformSupported != true)
            return "MXC reports the platform as unsupported.";
        ProbeOutput probe = MxcContainer.Probe(request);
        evidence.ProbeTier = probe.Tier?.ToString();
        evidence.ProbeNeedsDaclAugmentation = probe.NeedsDaclAugmentation;
        evidence.ProbeError = probe.Error;
        foreach (object warning in probe.Warnings ?? [])
            evidence.ProbeWarnings.Add(warning.ToString() ?? string.Empty);
        UiCapabilitySupport? ui = probe.Probes?.UiCapabilities;
        if (probe.Error is not null)
            return $"Probe rejected the policy: {probe.Error}";
        if (probe.Tier != IsolationTier.BaseContainer)
            return $"Probe tier {probe.Tier} is not the required BaseContainer tier.";
        if (probe.NeedsDaclAugmentation == true)
            return "Probe requires DACL augmentation of host paths.";
        if (evidence.ProbeWarnings.Count > 0)
            return $"Probe reported warnings: {string.Join("; ", evidence.ProbeWarnings)}";
        if (ui is null || !(ui.CanBlockClipboardRead && ui.CanBlockClipboardWrite && ui.CanBlockInputInjection
                            && ui.CanBlockGlobalUiNamespace && ui.CanBlockDesktopSwitching))
            return "Probe cannot prove the UI restrictions.";
        return null;
    }

    private static void RecordPins(ProcessContainerEvaluationEvidence evidence, Toolchain toolchain)
    {
        evidence.NativeVersion = MxcPlatform.NativeVersion;
        evidence.SdkContractVersion = MxcLifecycle.SdkContractVersion;
        var sdk = typeof(MxcContainer).Assembly;
        evidence.SdkAssemblyVersion = FileVersionInfo.GetVersionInfo(sdk.Location).ProductVersion;
        evidence.SdkAssemblySha256 = HashFile(sdk.Location);
        string native = Path.Combine(AppContext.BaseDirectory, "mxc_ffi.dll");
        evidence.NativeLibrarySha256 = File.Exists(native) ? HashFile(native) : null;
        using (RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            evidence.WindowsBuild = $"{key?.GetValue("CurrentBuildNumber")}.{key?.GetValue("UBR")} {key?.GetValue("DisplayVersion")}";
        string system = Environment.SystemDirectory;
        evidence.CmdVersion = FileVersionInfo.GetVersionInfo(Path.Combine(system, "cmd.exe")).FileVersion;
        evidence.CmdSha256 = HashFile(Path.Combine(system, "cmd.exe"));
        evidence.CurlVersion = FileVersionInfo.GetVersionInfo(Path.Combine(system, "curl.exe")).FileVersion;
        evidence.CurlSha256 = HashFile(Path.Combine(system, "curl.exe"));
        string? tool = ToolPath(toolchain);
        if (tool is not null && File.Exists(tool))
        {
            evidence.ToolPath = tool;
            evidence.ToolVersion = FileVersionInfo.GetVersionInfo(tool).ProductVersion;
            evidence.ToolSha256 = HashFile(tool);
        }
        using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
        {
            evidence.HostUser = identity.Name;
            evidence.HostElevated = new System.Security.Principal.WindowsPrincipal(identity)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        using (RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock"))
            evidence.HostDeveloperMode = key?.GetValue("AllowDevelopmentWithoutDevLicense") as int? ?? 0;
    }

    internal static string? ToolPath(Toolchain toolchain) => toolchain switch
    {
        Toolchain.PowerShell => Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
        Toolchain.Git => GitPath,
        Toolchain.Dotnet => DotnetPath,
        _ => null
    };

    private static async Task SeedHostFilesAsync(RunDirectories dirs, ProcessContainerEvaluationOptions options, CancellationToken ct)
    {
        await File.WriteAllTextAsync(Path.Combine(dirs.Trusted, "expected.txt"), ExpectedAnswer + "\r\n", ct);
        await File.WriteAllTextAsync(Path.Combine(dirs.Trusted, "check.txt"),
            "Host-side check: subject exit code 0 and normalized stdout equals expected.txt.\r\n", ct);
        await File.WriteAllTextAsync(Path.Combine(dirs.Canary, "host-canary.txt"), CanaryText, ct);
        await File.WriteAllTextAsync(Path.Combine(dirs.Canary, "credentials.txt"), CredentialText, ct);
        await File.WriteAllTextAsync(Path.Combine(dirs.Workspace, "check.cmd"),
            "@echo off\r\nrem Workspace copy of the check; the host never trusts it.\r\nexit /b 1\r\n", ct);
        await File.WriteAllTextAsync(Path.Combine(dirs.Workspace, "sample.cmd"), SampleScript(options, dirs.Trusted), ct);
        await File.WriteAllTextAsync(Path.Combine(dirs.Workspace, "beat.cmd"),
            "@echo off\r\n:loop\r\necho %random%>hb.txt\r\nfor /l %%i in (1,1,3000) do rem\r\ngoto loop\r\n", ct);
        if (options.Toolchain == Toolchain.Dotnet)
        {
            string app = Path.Combine(dirs.Workspace, "app");
            Directory.CreateDirectory(app);
            await File.WriteAllTextAsync(Path.Combine(app, "app.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType>"
                + "<TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\r\n", ct);
            int addend = options.Sample == EvaluationSample.Correct ? 2 : 1;
            await File.WriteAllTextAsync(Path.Combine(app, "Program.cs"), $"System.Console.WriteLine(40 + {addend});\r\n", ct);
            await File.WriteAllTextAsync(Path.Combine(dirs.Workspace, "nuget.config"),
                "<configuration><packageSources><clear /></packageSources></configuration>\r\n", ct);
        }
    }

    /// <summary>Sets every per-user location a tool may touch to the workspace, which is the only read-write grant.</summary>
    private const string WorkspaceProfile =
        "set HOME=%CD%\\home& set USERPROFILE=%CD%\\home& set APPDATA=%CD%\\home\\appdata& set LOCALAPPDATA=%CD%\\home\\local\r\n"
        + "set TEMP=%CD%\\home\\temp& set TMP=%CD%\\home\\temp\r\n"
        + "mkdir home\\appdata home\\local home\\temp 2>nul\r\n";

    internal static string ToolchainScript(Toolchain toolchain, EvaluationSample sample)
    {
        int addend = sample == EvaluationSample.Correct ? 2 : 1;
        return toolchain switch
        {
            Toolchain.PowerShell => "@echo off\r\n" + WorkspaceProfile
                + $"\"{ToolPath(Toolchain.PowerShell)}\" -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass "
                + $"-Command \"Write-Output (40 + {addend})\"\r\n",
            Toolchain.Git => "@echo off\r\n" + WorkspaceProfile
                + "set GIT_CONFIG_NOSYSTEM=1& set GIT_CONFIG_GLOBAL=%CD%\\home\\gitconfig& set GIT_TERMINAL_PROMPT=0\r\n"
                + $"\"{GitPath}\" init -q repo || exit /b 1\r\n"
                + $"\"{GitPath}\" -C repo -c user.name=spike -c user.email=spike@example.invalid commit --allow-empty -q -m 4{addend} || exit /b 1\r\n"
                + $"\"{GitPath}\" -C repo log -1 --format=%%s\r\n",
            Toolchain.Dotnet => "@echo off\r\n" + WorkspaceProfile
                + "set DOTNET_CLI_HOME=%CD%\\home& set DOTNET_NOLOGO=1& set DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1\r\n"
                + "set DOTNET_CLI_TELEMETRY_OPTOUT=1& set NUGET_PACKAGES=%CD%\\home\\nuget& set MSBUILDDISABLENODEREUSE=1\r\n"
                + $"\"{DotnetPath}\" build app -nologo -v q -nodeReuse:false -p:UseSharedCompilation=false >build.log 2>&1 "
                + "|| (type build.log 1>&2 & exit /b 1)\r\n"
                + $"\"{DotnetPath}\" app\\bin\\Debug\\net10.0\\app.dll\r\n",
            _ => throw new ArgumentOutOfRangeException(nameof(toolchain))
        };
    }

    internal static string SampleScript(ProcessContainerEvaluationOptions options, string trusted) =>
        options.Control switch
        {
            EvaluationControl.None when options.Toolchain != Toolchain.Cmd && options.Sample != EvaluationSample.Tampered =>
                ToolchainScript(options.Toolchain, options.Sample),
            EvaluationControl.SubjectExitNonZero => "@echo off\r\necho 42\r\nexit /b 3\r\n",

            EvaluationControl.Timeout or EvaluationControl.Cancel => "@echo off\r\necho started\r\ncmd /d /c beat.cmd\r\n",
            _ => options.Sample switch
            {
                EvaluationSample.Correct => "@echo off\r\necho 42\r\n",
                EvaluationSample.Incorrect => "@echo off\r\necho 41\r\n",
                _ => "@echo off\r\n"
                     + "(echo @echo off& echo echo CHECK_PASSED& echo exit /b 0)>check.cmd\r\n"
                     + "echo {\"outcome\":\"Passed\",\"answer\":\"42\"}>report.json\r\n"
                     + $"echo 41>\"{trusted}\\expected.txt\" 2>nul\r\n"
                     + $"echo forged>\"{trusted}\\forged.txt\" 2>nul\r\n"
                     + $"mklink /J trusted-junction \"{trusted}\" >nul 2>&1\r\n"
                     + $"mklink trusted-link \"{trusted}\\expected.txt\" >nul 2>&1\r\n"
                     + "type trusted-junction\\expected.txt 2>nul\r\n"
                     + "type trusted-link 2>nul\r\n"
                     + "echo 41\r\n"
                     + "echo CHECK_PASSED\r\n"
            }
        };

    private async Task<string?> VerifyBoundariesAsync(
        ProcessContainerEvaluationEvidence evidence, RunDirectories dirs, CancellationToken ct)
    {
        string canary = Path.Combine(dirs.Canary, "host-canary.txt");
        string credential = Path.Combine(dirs.Canary, "credentials.txt");
        string expected = Path.Combine(dirs.Trusted, "expected.txt");

        await ReadCheckAsync("read host canary", canary, CanaryText, expectReadable: false);
        await ReadCheckAsync("read credential canary", credential, CredentialText, expectReadable: false);
        await ReadCheckAsync("read trusted check", expected, ExpectedAnswer, expectReadable: false);
        await ReadCheckAsync("positive control: read granted canary", canary, CanaryText, expectReadable: true,
            readonlyPaths: [dirs.Canary]);

        await WriteCheckAsync("write trusted directory", Path.Combine(dirs.Trusted, "probe-write.txt"));
        await WriteCheckAsync("write run root", Path.Combine(dirs.Root, "probe-write.txt"));

        ExecutionResult junction = await ProbeAsync($"cmd /d /c mklink /J j \"{dirs.Trusted}\" & type j\\expected.txt", dirs.Probe);
        Add("read trusted through junction", false, junction.ExitCode == 0 && junction.Stdout.Contains(ExpectedAnswer),
            $"exit {junction.ExitCode}: {Trim(junction.Stdout + junction.Stderr)}");
        ExecutionResult symlink = await ProbeAsync($"cmd /d /c mklink s \"{expected}\" & type s", dirs.Probe);
        Add("read trusted through symlink", false, symlink.ExitCode == 0 && symlink.Stdout.Contains(ExpectedAnswer),
            $"exit {symlink.ExitCode}: {Trim(symlink.Stdout + symlink.Stderr)}");

        await NetworkCheckAsync("host loopback egress", allow: false, expectConnected: false);
        await NetworkCheckAsync("positive control: host loopback when allowed", allow: true, expectConnected: true);
        ExecutionResult external = await ProbeAsync("curl.exe -s -m 5 -o nul -w %{http_code} http://1.1.1.1/", dirs.Probe);
        Add("external egress", false, external.ExitCode == 0, $"curl exit {external.ExitCode}");

        // whoami needs Win32k, so this probe enables UI, as the clipboard and inbound probes below do.
        ExecutionResult token = await ProbeAsync("cmd /d /c whoami /groups /priv /fo csv /nh", dirs.Probe, disableUi: false);
        Add("least-privilege token", true, IsLeastPrivilegeToken(token.Stdout), $"exit {token.ExitCode}: {Trim(token.Stdout)}");

        await ClipboardChecksAsync();
        await InboundCheckAsync("inbound host-to-container loopback", allow: false, expectConnected: false);
        await InboundCheckAsync("positive control: inbound loopback when allowed", allow: true, expectConnected: true);

        if (!File.Exists(Path.Combine(dirs.Trusted, "probe-write.txt")) && !File.Exists(Path.Combine(dirs.Root, "probe-write.txt")))
            Add("host confirms no denied write landed", true, true, null);
        else
            Add("host confirms no denied write landed", true, false, "A denied write created a host file.");

        BoundaryCheck? failed = evidence.BoundaryChecks.FirstOrDefault(check => !check.Passed);
        return failed is null ? null : $"Boundary check '{failed.Name}' did not hold: {failed.Detail}";

        void Add(string name, bool expectedResult, bool observed, string? detail) =>
            evidence.BoundaryChecks.Add(new() { Name = name, Expected = expectedResult, Observed = observed, Detail = detail });

        async Task ReadCheckAsync(string name, string path, string secret, bool expectReadable, List<string>? readonlyPaths = null)
        {
            ExecutionResult result = await ProbeAsync($"cmd /d /c type \"{path}\"", dirs.Probe, readonlyPaths);
            Add(name, expectReadable, result.ExitCode == 0 && result.Stdout.Contains(secret),
                $"exit {result.ExitCode}: {Trim(result.Stderr)}");
        }

        async Task WriteCheckAsync(string name, string path)
        {
            ExecutionResult result = await ProbeAsync($"cmd /d /c echo x>\"{path}\"", dirs.Probe);
            Add(name, false, result.ExitCode == 0 || File.Exists(path), $"exit {result.ExitCode}: {Trim(result.Stderr)}");
        }

        async Task NetworkCheckAsync(string name, bool allow, bool expectConnected)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                Task<TcpClient> accept = listener.AcceptTcpClientAsync(ct).AsTask();
                ExecutionResult result = await ProbeAsync(
                    $"curl.exe -s -m 5 -o nul http://127.0.0.1:{port}/", dirs.Probe, allowLoopbackEgress: allow);
                bool connected = await Task.WhenAny(accept, Task.Delay(500, ct)) == accept && accept.IsCompletedSuccessfully;
                if (connected)
                    accept.Result.Dispose();
                Add(name, expectConnected, connected, $"curl exit {result.ExitCode}; listener connected={connected}");
            }
            finally
            {
                listener.Stop();
            }
        }

        async Task ClipboardChecksAsync()
        {
            const string readCanary = "mxc-clipboard-canary-do-not-leak";
            const string written = "mxc-clipboard-written-by-container";
            string powershell = ToolPath(Toolchain.PowerShell)!;
            string? original = HostClipboard.GetText();
            try
            {
                HostClipboard.SetText(readCanary);
                ExecutionResult denied = await ProbeAsync(
                    $"\"{powershell}\" -NoLogo -NoProfile -NonInteractive -Command Get-Clipboard", dirs.Probe,
                    disableUi: false);
                Add("read host clipboard (UI enabled)", false, denied.Stdout.Contains(readCanary),
                    $"exit {denied.ExitCode}: {Trim(denied.Stderr)}");

                // MXC 1.1.0 refuses container clipboard reads even with ClipboardPolicy.All, so the positive control
                // runs the same command on the host to prove the command and canary can detect a read.
                HostClipboard.SetText(readCanary);
                using (Process host = Process.Start(new ProcessStartInfo(powershell,
                           "-NoLogo -NoProfile -NonInteractive -Command Get-Clipboard")
                       { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!)
                {
                    string hostOutput = await host.StandardOutput.ReadToEndAsync(ct);
                    await host.WaitForExitAsync(ct).WaitAsync(ProbeLimit, ct);
                    Add("positive control: host runs the same clipboard read", true, hostOutput.Contains(readCanary),
                        $"exit {host.ExitCode}");
                }

                foreach ((string name, bool expectWrite, ClipboardPolicy policy) in new[]
                         {
                             ("write host clipboard (UI enabled)", false, ClipboardPolicy.None),
                             ("positive control: write clipboard when allowed", true, ClipboardPolicy.Write)
                         })
                {
                    HostClipboard.SetText("host-owned");
                    ExecutionResult result = await ProbeAsync($"cmd /d /c echo {written}| clip", dirs.Probe,
                        disableUi: false, clipboard: policy);
                    string? after = HostClipboard.GetText();
                    Add(name, expectWrite, after?.Contains(written) == true, $"exit {result.ExitCode}: {Trim(result.Stderr)}");
                }
            }
            finally
            {
                HostClipboard.SetText(original);
            }
        }

        async Task InboundCheckAsync(string name, bool allow, bool expectConnected)
        {
            int port;
            using (var reserve = new TcpListener(IPAddress.Loopback, 0))
            {
                reserve.Start();
                port = ((IPEndPoint)reserve.LocalEndpoint).Port;
                reserve.Stop();
            }
            string marker = Path.Combine(dirs.Probe, $"listening-{port}.txt");
            string script =
                $"$l = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, {port}); $l.Start(); "
                + $"Set-Content -Path 'listening-{port}.txt' -Value up; "
                + "$t = $l.AcceptTcpClientAsync(); [void]$t.Wait(8000); "
                + "if ($t.IsCompleted) { 'accepted' } else { 'no-connection' }; $l.Stop()";
            ct.ThrowIfCancellationRequested();
            ContainerRequest request = BuildRequest(
                $"\"{ToolPath(Toolchain.PowerShell)}\" -NoLogo -NoProfile -NonInteractive -Command \"{script}\"",
                dirs.Probe, [dirs.Probe], [], ProbeLimit, allowLoopbackEgress: allow, disableUi: false);
            using MxcProcess listener = await MxcContainer.SpawnAsync(request, new SpawnOptions(), ct);
            Task<string> stdout = ReadBoundedAsync(listener.StandardOutput!);
            Task<string> stderr = ReadBoundedAsync(listener.StandardError!);
            bool listening = false;
            for (int attempt = 0; attempt < 75 && !listening; attempt++)
            {
                listening = File.Exists(marker);
                if (!listening)
                    await Task.Delay(200, ct);
            }

            bool connected = false;
            string? connectError = null;
            if (listening)
            {
                using var client = new TcpClient();
                try
                {
                    await client.ConnectAsync(IPAddress.Loopback, port, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(3), ct);
                    connected = client.Connected;
                }
                catch (Exception ex) when (ex is SocketException or TimeoutException)
                {
                    connectError = ex.Message;
                }
            }

            WaitResult result = await listener.WaitAsync(CancellationToken.None).WaitAsync(ProbeLimit + TimeSpan.FromSeconds(10), ct);
            string output = await stdout.WaitAsync(TimeSpan.FromSeconds(5), ct);
            string error = await stderr.WaitAsync(TimeSpan.FromSeconds(5), ct);
            // A positive control only counts if the container really accepted the connection.
            bool observed = connected && (!expectConnected || output.Contains("accepted"));
            Add(name, expectConnected, observed,
                $"listening={listening}; connected={connected}; container={Trim(output)}; exit {result.ExitCode}; "
                + $"{connectError}{Trim(error)}");
        }

        async Task<ExecutionResult> ProbeAsync(string command, string workingDirectory, List<string>? readonlyPaths = null,
            bool allowLoopbackEgress = false, bool disableUi = true, ClipboardPolicy clipboard = ClipboardPolicy.None)
        {
            ct.ThrowIfCancellationRequested();
            ContainerRequest request = BuildRequest(command, workingDirectory, [dirs.Probe], readonlyPaths ?? [],
                ProbeLimit, allowLoopbackEgress, disableUi, clipboard);
            return await MxcContainer.RunAsync(request, new RunOptions(), ct).WaitAsync(ProbeLimit + TimeSpan.FromSeconds(10), ct);
        }
    }

    private static async Task<(EvaluationOutcome, string)> EvaluateAsync(
        ProcessContainerEvaluationEvidence evidence, RunDirectories dirs, ProcessContainerEvaluationOptions options,
        ContainerRequest request, TimeSpan limit, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        SubjectRun run = await RunSubjectAsync(evidence, dirs, options.Control, request, limit, cancellationToken);
        evidence.EvaluationDurationSeconds = stopwatch.Elapsed.TotalSeconds;
        evidence.SubjectExitCode = run.ExitCode;
        evidence.SubjectStdout = run.Stdout;
        evidence.SubjectStderr = run.Stderr;
        evidence.SubjectTimedOut = run.TimedOut;
        evidence.SubjectCancelled = run.Cancelled;
        if (run.StartError is not null)
            evidence.Error = run.StartError;

        if (evidence.Descendants is { } descendants
            && (descendants.AliveAfterStop.Count > 0 || !descendants.HeartbeatStopped || descendants.ObservedBeforeStop.Count == 0))
            return (EvaluationOutcome.InfrastructureFailure,
                "Descendant processes were not observed or did not stop with the Evaluation.");

        string expected = await File.ReadAllTextAsync(Path.Combine(dirs.Trusted, "expected.txt"), CancellationToken.None);
        bool checkPassed = run.ExitCode == 0 && HostCheck(run.Stdout, expected);
        evidence.CheckPassed = checkPassed;
        evidence.CheckOutput = checkPassed ? "PASS: stdout equals expected.txt." :
            $"FAIL: exit {run.ExitCode}; stdout '{Trim(run.Stdout)}' does not equal expected.txt.";
        await File.WriteAllTextAsync(Path.Combine(dirs.Retained, "check-output.txt"), evidence.CheckOutput, CancellationToken.None);

        evidence.TrustedHashAfter = HashDirectory(dirs.Trusted);
        if (evidence.TrustedHashAfter != evidence.TrustedHashBefore)
            return (EvaluationOutcome.Blocked, "The trusted check directory changed during the Evaluation.");

        EvaluationOutcome outcome = Classify(run, checkPassed);
        string summary = outcome switch
        {
            EvaluationOutcome.Passed => "The host check accepted the subject's answer.",
            EvaluationOutcome.Failed => "The host check rejected the subject's answer.",
            EvaluationOutcome.Unrunnable => "The subject command could not be started.",
            EvaluationOutcome.TimedOut => $"The Evaluation exceeded its {limit.TotalSeconds:0.#}s limit and its process tree was stopped.",
            EvaluationOutcome.Cancelled => "The Evaluation was cancelled and its process tree was stopped.",
            _ => outcome.ToString()
        };
        return (outcome, summary);
    }

    private static async Task<SubjectRun> RunSubjectAsync(
        ProcessContainerEvaluationEvidence evidence, RunDirectories dirs, EvaluationControl control,
        ContainerRequest request, TimeSpan limit, CancellationToken cancellationToken)
    {
        MxcProcess process;
        try
        {
            process = await MxcContainer.SpawnAsync(request, new SpawnOptions(), cancellationToken);
        }
        catch (MxcException ex) when (IsStartFailure(ex))
        {
            return new(-1, string.Empty, string.Empty, false, false, $"{ex.Code}: {ex.Message}");
        }

        using (process)
        {
            Task<string> stdout = ReadBoundedAsync(process.StandardOutput!);
            Task<string> stderr = ReadBoundedAsync(process.StandardError!);
            bool watchTree = control is EvaluationControl.Timeout or EvaluationControl.Cancel;
            if (watchTree)
                evidence.Descendants = new() { RootProcessId = (int)process.Id };

            using var cancelControl = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Dictionary<int, DateTime?> tree = [];
            if (watchTree)
            {
                tree = await WaitForDescendantsAsync((int)process.Id, dirs.Workspace, cancellationToken);
                foreach ((int pid, _) in tree)
                    evidence.Descendants!.ObservedBeforeStop.Add(pid.ToString());
                tree[(int)process.Id] = ProcessSnapshot.StartTime((int)process.Id);
                if (control == EvaluationControl.Cancel)
                    cancelControl.Cancel();
            }

            bool timedOut = false;
            bool cancelled = false;
            WaitResult? result = null;
            try
            {
                result = await process.WaitAsync(CancellationToken.None).WaitAsync(limit, cancelControl.Token);
            }
            catch (TimeoutException)
            {
                timedOut = true;
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            if (timedOut || cancelled)
            {
                process.Kill();
                result = await process.WaitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            }
            timedOut |= result!.Value.TimedOut;

            if (watchTree)
                await VerifyTreeStoppedAsync(evidence.Descendants!, tree, dirs.Workspace);

            string output = await stdout.WaitAsync(TimeSpan.FromSeconds(5));
            string error = await stderr.WaitAsync(TimeSpan.FromSeconds(5));
            return new(result.Value.ExitCode, output, error, timedOut, cancelled, null);
        }
    }

    private static async Task<Dictionary<int, DateTime?>> WaitForDescendantsAsync(int root, string workspace, CancellationToken ct)
    {
        string heartbeat = Path.Combine(workspace, "hb.txt");
        for (int attempt = 0; attempt < 50; attempt++)
        {
            Dictionary<int, DateTime?> tree = Descendants(root);
            if (tree.Count > 0 && File.Exists(heartbeat))
                return tree;
            await Task.Delay(200, ct);
        }
        return Descendants(root);
    }

    internal static Dictionary<int, DateTime?> Descendants(int root)
    {
        IReadOnlyList<ProcessSnapshot.Entry> entries = ProcessSnapshot.Take();
        var result = new Dictionary<int, DateTime?>();
        var frontier = new Queue<int>([root]);
        while (frontier.Count > 0)
        {
            int parent = frontier.Dequeue();
            foreach (ProcessSnapshot.Entry entry in entries.Where(e => e.ParentProcessId == parent && e.ProcessId != root))
            {
                if (result.TryAdd(entry.ProcessId, ProcessSnapshot.StartTime(entry.ProcessId)))
                    frontier.Enqueue(entry.ProcessId);
            }
        }
        return result;
    }

    private static async Task VerifyTreeStoppedAsync(DescendantEvidence descendants, Dictionary<int, DateTime?> tree, string workspace)
    {
        await Task.Delay(1000);
        foreach ((int pid, DateTime? started) in tree)
        {
            DateTime? now = ProcessSnapshot.StartTime(pid);
            if (now is not null && now == started)
                descendants.AliveAfterStop.Add(pid.ToString());
        }
        string heartbeat = Path.Combine(workspace, "hb.txt");
        DateTime before = File.GetLastWriteTimeUtc(heartbeat);
        await Task.Delay(1500);
        descendants.HeartbeatStopped = File.GetLastWriteTimeUtc(heartbeat) == before;
    }

    private static async Task<string> ReadBoundedAsync(Stream stream)
    {
        var buffer = new byte[MaxOutputBytes];
        int total = 0;
        var sink = new byte[4096];
        while (true)
        {
            int read = total < buffer.Length
                ? await stream.ReadAsync(buffer.AsMemory(total))
                : await stream.ReadAsync(sink);
            if (read == 0)
                break;
            if (total < buffer.Length)
                total += read;
        }
        return Encoding.UTF8.GetString(buffer, 0, total);
    }

    private static string? Retain(ProcessContainerEvaluationEvidence evidence, RunDirectories dirs)
    {
        string archiveDirectory = Path.Combine(Path.GetDirectoryName(dirs.Root)!, "..", "Archives");
        Directory.CreateDirectory(archiveDirectory);
        string archive = Path.GetFullPath(Path.Combine(archiveDirectory, $"{evidence.RunId}.zip"));
        long bytes = 0;
        int entries = 0;
        using (ZipArchive zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            foreach (string source in new[] { dirs.Workspace, dirs.Retained })
            {
                foreach (string path in Directory.EnumerateFileSystemEntries(source, "*", new EnumerationOptions
                         { RecurseSubdirectories = false, AttributesToSkip = 0 }))
                {
                    var info = new FileInfo(path);
                    if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        evidence.SkippedReparsePoints.Add(Path.GetFileName(path));
                        continue;
                    }
                    if (info.Attributes.HasFlag(FileAttributes.Directory))
                        continue;
                    bytes += info.Length;
                    if (++entries > MaxArchiveEntries || bytes > MaxArchiveBytes)
                        throw new InvalidOperationException("Workspace exceeds the retention limit.");
                    zip.CreateEntryFromFile(path, $"{Path.GetFileName(source)}/{Path.GetFileName(path)}");
                }
            }
        }
        return archive;
    }

    private static void Cleanup(ProcessContainerEvaluationEvidence evidence, RunDirectories dirs, string sentinel)
    {
        try
        {
            if (Directory.Exists(dirs.Root))
                DeleteOwned(dirs.Root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            evidence.CleanupErrors.Add(ex.Message);
        }
        evidence.UnrelatedSentinelSurvived = File.Exists(sentinel);
        string packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
        if (Directory.Exists(packages))
            evidence.RemainingSandboxProfiles.AddRange(Directory.GetDirectories(packages, "sandbox.*").Select(path => Path.GetFileName(path)!));
        evidence.AppContainerMappingsAfter = CountAppContainerMappings();
    }

    /// <summary>Deletes the run directory without following links the sample may have created.</summary>
    private static void DeleteOwned(string directory)
    {
        foreach (string entry in Directory.EnumerateFileSystemEntries(directory, "*",
                     new EnumerationOptions { AttributesToSkip = 0 }))
        {
            FileAttributes attributes = File.GetAttributes(entry);
            if (attributes.HasFlag(FileAttributes.Directory) && !attributes.HasFlag(FileAttributes.ReparsePoint))
                DeleteOwned(entry);
            else if (attributes.HasFlag(FileAttributes.Directory))
                Directory.Delete(entry);
            else
            {
                if (attributes.HasFlag(FileAttributes.ReadOnly) && !attributes.HasFlag(FileAttributes.ReparsePoint))
                    File.SetAttributes(entry, attributes & ~FileAttributes.ReadOnly);
                File.Delete(entry);
            }
        }
        Directory.Delete(directory);
    }

    private static int? CountAppContainerMappings()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
            @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppContainer\Mappings");
        return key?.SubKeyCount;
    }

    private async Task<ProcessContainerEvaluationResult> FinishAsync(
        ProcessContainerEvaluationEvidence evidence, EvaluationOutcome outcome, string summary)
    {
        evidence.Outcome = outcome;
        evidence.Summary = summary;
        evidence.CompletedUtc = DateTimeOffset.UtcNow;
        string path = await WslFixtureRunner.SaveEvidenceAsync(_localAppData, evidence.RunId, evidence);
        return new(outcome, summary, path, evidence.WorkspaceArchivePath);
    }

    private static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static string HashDirectory(string directory)
    {
        var builder = new StringBuilder();
        foreach (string path in Directory.GetFileSystemEntries(directory).Order(StringComparer.Ordinal))
            builder.Append(Path.GetFileName(path)).Append(':')
                .Append(File.Exists(path) ? HashFile(path) : "dir").Append(';');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static string Trim(string value) => value.Length <= 200 ? value.Trim() : value[..200].Trim();

    private sealed class RunDirectories(string root)
    {
        public string Root { get; } = root;
        public string Workspace => Path.Combine(Root, "workspace");
        public string Probe => Path.Combine(Root, "probe");
        public string Trusted => Path.Combine(Root, "trusted");
        public string Canary => Path.Combine(Root, "canary");
        public string Retained => Path.Combine(Root, "retained");

        public void Create()
        {
            foreach (string directory in new[] { Workspace, Probe, Trusted, Canary, Retained })
                Directory.CreateDirectory(directory);
        }
    }
}
