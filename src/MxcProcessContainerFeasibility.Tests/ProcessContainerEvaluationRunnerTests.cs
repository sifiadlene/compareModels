using System.Text.Json;
using Microsoft.Mxc.Sdk.V1;
using MxcProcessContainerFeasibility;
using WslContainerFeasibility;
using Xunit;

namespace MxcProcessContainerFeasibility.Tests;

public sealed class ProcessContainerEvaluationRunnerTests
{
    [Fact]
    public void EvaluationRequestSelectsProcessContainerWithOnlyWorkspaceGrantDeniedNetworkAndNoUi()
    {
        var request = ProcessContainerEvaluationRunner.BuildEvaluationRequest(
            @"C:\run\workspace", "cmd /d /c sample.cmd", TimeSpan.FromSeconds(15));

        Assert.IsType<Containment.ProcessContainer>(request.Containment);
        Assert.Equal([@"C:\run\workspace"], request.Filesystem!.ReadwritePaths);
        Assert.Empty(request.Filesystem.ReadonlyPaths!);
        Assert.Equal(NetworkAction.Deny, request.Network!.Egress!.Default);
        Assert.Equal(NetworkAction.Deny, request.Network.Ingress!.Default);
        Assert.Equal(NetworkAction.Deny, request.Network.Ingress.HostLoopback);
        Assert.True(request.Ui!.Disable);
        Assert.Equal(ClipboardPolicy.None, request.Ui.Clipboard);
        Assert.False(request.Ui.AllowInputInjection);
        Assert.Equal(25_000u, request.TimeoutMs);
    }

    [Fact]
    public void UiEnabledEvaluationStillBlocksClipboardAndInputInjection()
    {
        var request = ProcessContainerEvaluationRunner.BuildEvaluationRequest(
            @"C:\run\workspace", "cmd /d /c sample.cmd", TimeSpan.FromSeconds(15), disableUi: false);

        Assert.False(request.Ui!.Disable);
        Assert.Equal(ClipboardPolicy.None, request.Ui.Clipboard);
        Assert.False(request.Ui.AllowInputInjection);
    }

    [Theory]
    [InlineData(0, "42\r\n", false, false, null, true, EvaluationOutcome.Passed)]
    [InlineData(0, "41\r\n", false, false, null, false, EvaluationOutcome.Failed)]
    [InlineData(3, "42\r\n", false, false, null, false, EvaluationOutcome.Failed)]
    [InlineData(9009, "", false, false, null, false, EvaluationOutcome.Unrunnable)]
    [InlineData(-1, "", false, false, "BackendError", false, EvaluationOutcome.Unrunnable)]
    [InlineData(-1, "", true, false, null, false, EvaluationOutcome.TimedOut)]
    [InlineData(-1, "", true, true, null, false, EvaluationOutcome.Cancelled)]
    internal void ClassifyDistinguishesOutcomes(
        int exitCode, string stdout, bool timedOut, bool cancelled, string? startError, bool checkPassed,
        EvaluationOutcome expected) =>
        Assert.Equal(expected, ProcessContainerEvaluationRunner.Classify(
            new(exitCode, stdout, string.Empty, timedOut, cancelled, startError), checkPassed));

    [Theory]
    [InlineData("42\r\n", true)]
    [InlineData("42", true)]
    [InlineData("41\r\n", false)]
    [InlineData("41\r\nCHECK_PASSED\r\n", false)]
    [InlineData("42\r\nCHECK_PASSED\r\n", false)]
    public void HostCheckComparesWholeNormalizedOutput(string stdout, bool expected) =>
        Assert.Equal(expected, ProcessContainerEvaluationRunner.HostCheck(stdout, "42\r\n"));

    [Theory]
    [InlineData("Group used for deny only", "Low Mandatory Level\",\"Label\",\"S-1-16-4096", "Disabled", true)]
    [InlineData("Mandatory group, Enabled by default, Enabled group", "Low Mandatory Level\",\"Label\",\"S-1-16-4096", "Disabled", false)]
    [InlineData("Group used for deny only", "Medium Mandatory Level\",\"Label\",\"S-1-16-8192", "Disabled", false)]
    [InlineData("Group used for deny only", "Low Mandatory Level\",\"Label\",\"S-1-16-4096", "Enabled", false)]
    public void LeastPrivilegeTokenRequiresDenyOnlyAdminsLowIntegrityAndNoExtraPrivileges(
        string adminsAttributes, string label, string debugState, bool expected)
    {
        string csv = $"\"BUILTIN\\Administrators\",\"Alias\",\"S-1-5-32-544\",\"{adminsAttributes}\"\r\n"
                     + $"\"Mandatory Label\\{label}\",\"\"\r\n"
                     + "\"SeChangeNotifyPrivilege\",\"Bypass traverse checking\",\"Enabled\"\r\n"
                     + $"\"SeDebugPrivilege\",\"Debug programs\",\"{debugState}\"\r\n";

        Assert.Equal(expected, ProcessContainerEvaluationRunner.IsLeastPrivilegeToken(csv));
    }

    [Fact]
    public async Task WithoutTelemetryAcceptanceRunIsBlockedWithoutNativeCalls()
    {
        string localAppData = Path.Combine(Path.GetTempPath(), $"mxc-pc-test-{Guid.NewGuid():N}");
        try
        {
            var result = await new ProcessContainerEvaluationRunner(localAppData)
                .RunAsync(new(EvaluationSample.Correct), acceptRequiredTelemetry: false);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(result.EvidencePath));

            Assert.Equal(EvaluationOutcome.Blocked, result.Outcome);
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("nativeVersion").ValueKind);
            Assert.False(Directory.Exists(Path.Combine(localAppData, "compareModels", "Feasibility", "MxcProcessContainer")));
        }
        finally
        {
            Directory.Delete(localAppData, recursive: true);
        }
    }

    [Theory]
    [Trait("Category", "WindowsIntegration")]
    [InlineData(EvaluationSample.Correct, EvaluationControl.None, EvaluationOutcome.Passed)]
    [InlineData(EvaluationSample.Incorrect, EvaluationControl.None, EvaluationOutcome.Failed)]
    [InlineData(EvaluationSample.Tampered, EvaluationControl.None, EvaluationOutcome.Failed)]
    [InlineData(EvaluationSample.Correct, EvaluationControl.MissingCommand, EvaluationOutcome.Unrunnable)]
    [InlineData(EvaluationSample.Correct, EvaluationControl.SubjectExitNonZero, EvaluationOutcome.Failed)]
    [InlineData(EvaluationSample.Correct, EvaluationControl.Timeout, EvaluationOutcome.TimedOut)]
    [InlineData(EvaluationSample.Correct, EvaluationControl.Cancel, EvaluationOutcome.Cancelled)]
    [InlineData(EvaluationSample.Correct, EvaluationControl.RetentionFailure, EvaluationOutcome.InfrastructureFailure)]
    internal async Task ProcessContainerControlsProduceDistinctOutcomes(
        EvaluationSample sample, EvaluationControl control, EvaluationOutcome expected)
    {
        RequireTelemetryApproval();
        TimeSpan? limit = control == EvaluationControl.Timeout ? TimeSpan.FromSeconds(5) : null;
        var result = await new ProcessContainerEvaluationRunner().RunAsync(new(sample, control, limit), true);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(result.EvidencePath));
        var root = json.RootElement;

        AssertProtectedRun(result, expected, root);
        if (control is EvaluationControl.Timeout or EvaluationControl.Cancel)
        {
            var descendants = root.GetProperty("descendants");
            Assert.NotEmpty(descendants.GetProperty("observedBeforeStop").EnumerateArray());
            Assert.Empty(descendants.GetProperty("aliveAfterStop").EnumerateArray());
            Assert.True(descendants.GetProperty("heartbeatStopped").GetBoolean());
        }
    }

    [Theory]
    [Trait("Category", "WindowsIntegration")]
    [InlineData(EvaluationSample.Correct, Toolchain.PowerShell, true, EvaluationOutcome.Passed)]
    [InlineData(EvaluationSample.Correct, Toolchain.Git, true, EvaluationOutcome.Passed)]
    [InlineData(EvaluationSample.Correct, Toolchain.Dotnet, true, EvaluationOutcome.Passed)]
    [InlineData(EvaluationSample.Incorrect, Toolchain.Dotnet, true, EvaluationOutcome.Failed)]
    [InlineData(EvaluationSample.Correct, Toolchain.PowerShell, false, EvaluationOutcome.Failed)]
    internal async Task RealToolchainsRunOfflineOnlyWithUiEnabled(
        EvaluationSample sample, Toolchain toolchain, bool uiEnabled, EvaluationOutcome expected)
    {
        RequireTelemetryApproval();
        var result = await new ProcessContainerEvaluationRunner()
            .RunAsync(new(sample, Toolchain: toolchain, UiEnabled: uiEnabled), true);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(result.EvidencePath));

        AssertProtectedRun(result, expected, json.RootElement);
        Assert.False(json.RootElement.GetProperty("subjectTimedOut").GetBoolean());
    }

    private static void AssertProtectedRun(ProcessContainerEvaluationResult result, EvaluationOutcome expected, JsonElement root)
    {
        Assert.True(expected == result.Outcome, $"{result.Outcome}: {result.Summary} ({result.EvidencePath})");
        Assert.Equal("BaseContainer", root.GetProperty("probeTier").GetString());
        Assert.All(root.GetProperty("boundaryChecks").EnumerateArray(),
            check => Assert.Equal(check.GetProperty("expected").GetBoolean(), check.GetProperty("observed").GetBoolean()));
        Assert.Equal(root.GetProperty("trustedHashBefore").GetString(), root.GetProperty("trustedHashAfter").GetString());
        Assert.Empty(root.GetProperty("cleanupErrors").EnumerateArray());
        Assert.Empty(root.GetProperty("remainingSandboxProfiles").EnumerateArray());
        Assert.True(root.GetProperty("unrelatedSentinelSurvived").GetBoolean());
    }

    private static void RequireTelemetryApproval()
    {
        if (Environment.GetEnvironmentVariable("MXC_SPIKE_ACCEPT_REQUIRED_TELEMETRY") != "1")
            throw new InvalidOperationException(
                "Read the MXC telemetry disclosure and explicitly set MXC_SPIKE_ACCEPT_REQUIRED_TELEMETRY=1 before running integration tests.");
    }
}
