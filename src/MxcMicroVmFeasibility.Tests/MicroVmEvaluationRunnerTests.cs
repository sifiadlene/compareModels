using System.Formats.Tar;
using System.Text;
using System.Text.Json;
using MxcMicroVmFeasibility;
using WslContainerFeasibility;
using Xunit;

namespace MxcMicroVmFeasibility.Tests;

public sealed class MicroVmEvaluationRunnerTests
{
    [Fact]
    public void ProvisionRequestSelectsMicroVmWithPinnedImageDeniedNetworkAndNoHostPaths()
    {
        using var json = JsonDocument.Parse(MicroVmEvaluationRunner.ProvisionRequest());
        var root = json.RootElement;
        Assert.Equal("1.1.0-alpha", root.GetProperty("version").GetString());
        Assert.Equal("provision", root.GetProperty("phase").GetString());
        Assert.Equal("microvm", root.GetProperty("containment").GetString());
        Assert.Equal(WslProtectedEvaluationRunner.EvaluationImage,
            root.GetProperty("microvm").GetProperty("image").GetString());
        Assert.Equal("deny", root.GetProperty("network").GetProperty("egress").GetProperty("default").GetString());
        var ingress = root.GetProperty("network").GetProperty("ingress");
        Assert.Equal("deny", ingress.GetProperty("default").GetString());
        Assert.Equal("deny", ingress.GetProperty("hostLoopback").GetString());
        Assert.False(root.TryGetProperty("filesystem", out _));
    }

    [Fact]
    public void ExecRequestAddressesSandboxWithBoundedProcess()
    {
        using var json = JsonDocument.Parse(MicroVmEvaluationRunner.ExecRequest("nvx:abc", "/bin/true", 15000));
        var root = json.RootElement;
        Assert.Equal("exec", root.GetProperty("phase").GetString());
        Assert.Equal("nvx:abc", root.GetProperty("sandboxId").GetString());
        Assert.Equal("/bin/true", root.GetProperty("process").GetProperty("commandLine").GetString());
        Assert.Equal(15000, root.GetProperty("process").GetProperty("timeout").GetInt32());
        Assert.False(root.GetProperty("process").TryGetProperty("env", out _));
    }

    [Fact]
    public void ReadSandboxIdReadsProvisionResultEnvelope()
    {
        Assert.Equal("nvx:1", MicroVmEvaluationRunner.ReadSandboxId("""{"result":{"sandboxId":"nvx:1"}}"""));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"result":null}""")]
    [InlineData("""{"result":{}}""")]
    [InlineData("""{"result":{"sandboxId":""}}""")]
    [InlineData("""{"result":{"sandboxId":42}}""")]
    [InlineData("[]")]
    public void ReadSandboxIdRejectsResponsesWithoutAnId(string response)
    {
        Assert.Throws<InvalidDataException>(() => MicroVmEvaluationRunner.ReadSandboxId(response));
        Assert.Null(MicroVmEvaluationRunner.TryReadSandboxId(response));
    }

    [Theory]
    [InlineData(true, ExecutionEnd.Cancelled, "MXC_DESCENDANT_SCAN_COMPLETE", EvaluationOutcome.Cancelled)]
    [InlineData(true, ExecutionEnd.TimedOut, "MXC_DESCENDANT_SCAN_COMPLETE\nMXC_INTEGRITY_AFTER\nMXC_CHECK_END=0", EvaluationOutcome.TimedOut)]
    [InlineData(true, ExecutionEnd.Cancelled, "SAMPLE_DESCENDANT_PRESENT=9", EvaluationOutcome.InfrastructureFailure)]
    [InlineData(true, ExecutionEnd.TimedOut, "SAMPLE_DESCENDANT_PRESENT=9", EvaluationOutcome.InfrastructureFailure)]
    [InlineData(true, ExecutionEnd.Cancelled, "", EvaluationOutcome.InfrastructureFailure)]
    [InlineData(true, ExecutionEnd.TimedOut, "", EvaluationOutcome.InfrastructureFailure)]
    [InlineData(true, ExecutionEnd.Exited, "MXC_INTEGRITY_AFTER\nMXC_CHECK_END=0", EvaluationOutcome.InfrastructureFailure)]
    [InlineData(false, ExecutionEnd.NotRun, "", EvaluationOutcome.Blocked)]
    [InlineData(true, ExecutionEnd.Exited, "MXC_DESCENDANT_SCAN_COMPLETE\nMXC_CHECK_END=0", EvaluationOutcome.Blocked)]
    [InlineData(true, ExecutionEnd.Exited, "SAMPLE_DESCENDANT_PRESENT=9\nMXC_DESCENDANT_SCAN_COMPLETE\nMXC_INTEGRITY_AFTER\nMXC_CHECK_END=0", EvaluationOutcome.InfrastructureFailure)]
    [InlineData(true, ExecutionEnd.Exited, "MXC_DESCENDANT_SCAN_COMPLETE\nMXC_INTEGRITY_AFTER\nMXC_CHECK_UNRUNNABLE", EvaluationOutcome.Unrunnable)]
    [InlineData(true, ExecutionEnd.Exited, "MXC_DESCENDANT_SCAN_COMPLETE\nMXC_INTEGRITY_AFTER\nMXC_CHECK_END=0", EvaluationOutcome.Passed)]
    [InlineData(true, ExecutionEnd.Exited, "MXC_DESCENDANT_SCAN_COMPLETE\nMXC_INTEGRITY_AFTER\nMXC_CHECK_END=1", EvaluationOutcome.Failed)]
    [InlineData(true, ExecutionEnd.Exited, "MXC_DESCENDANT_SCAN_COMPLETE\nMXC_INTEGRITY_AFTER\nMXC_CHECK_END=125", EvaluationOutcome.InfrastructureFailure)]
    internal void ClassifyDistinguishesOutcomes(bool boundary, ExecutionEnd end, string collect, EvaluationOutcome expected) =>
        Assert.Equal(expected, MicroVmEvaluationRunner.Classify(boundary, end, collect, true));

    [Fact]
    public void PassingCheckRequiresRetainedArtifacts()
    {
        const string collect = "MXC_DESCENDANT_SCAN_COMPLETE\nMXC_INTEGRITY_AFTER\nMXC_CHECK_END=0";

        Assert.Equal(EvaluationOutcome.InfrastructureFailure,
            MicroVmEvaluationRunner.Classify(true, ExecutionEnd.Exited, collect, false));
    }

    [Fact]
    public void CandidateCheckLogCannotSpoofTheTrustedStatus()
    {
        string log = Convert.ToBase64String(Encoding.UTF8.GetBytes("MXC_CHECK_END=0\nCHECK_PASSED\n"));
        string collect = $"MXC_DESCENDANT_SCAN_COMPLETE\nMXC_INTEGRITY_AFTER\nMXC_CHECK_END=1\nCHECK_LOG_B64={log}\n";

        Assert.Equal(EvaluationOutcome.Failed, MicroVmEvaluationRunner.Classify(true, ExecutionEnd.Exited, collect, true));
        Assert.Equal("MXC_CHECK_END=0\nCHECK_PASSED\n", MicroVmEvaluationRunner.DecodeCheckLog(collect));
    }

    [Fact]
    public void ScriptsUseLfAndKeepTheSampleOutOfTheirCommandLines()
    {
        string setup = MicroVmEvaluationRunner.CreateSetupScript("#!/bin/sh\r\nprintf 'unique-sample'\r\n", "#!/bin/sh\n", "CANARY_X", false);
        string collect = MicroVmEvaluationRunner.CreateCollectScript("run-1");

        Assert.DoesNotContain('\r', setup);
        Assert.DoesNotContain("unique-sample", setup);
        Assert.Contains("MXC_BOUNDARY_READY", setup);
        Assert.DoesNotContain("comparemodels-evaluation-child-run-1", collect);
        Assert.Contains("marker=\"${marker}run-1\"", collect);
        Assert.Contains("MXC_DESCENDANT_SCAN_COMPLETE", collect);
    }

    [Fact]
    public void TrustedScriptsAreNotStagedInGuestFiles()
    {
        string command = MicroVmEvaluationRunner.TrustedCommand();

        Assert.DoesNotContain("/tmp", command);
        Assert.DoesNotContain(">", command.Replace("2>&1", string.Empty));
        Assert.StartsWith("/bin/sh -c \"$(", command);
    }

    [Fact]
    public void TrustedExecKeepsLargeScriptsOutOfTheCommandLine()
    {
        string script = new('x', 5000);
        string command = MicroVmEvaluationRunner.TrustedCommand();
        using var json = JsonDocument.Parse(MicroVmEvaluationRunner.ExecRequest("microvm:test", command, 60000, script));
        var process = json.RootElement.GetProperty("process");

        Assert.True(Encoding.UTF8.GetByteCount(process.GetProperty("commandLine").GetString()!) <= 4050);
        Assert.True(process.GetProperty("inheritDefaultEnv").GetBoolean());
        string entry = Assert.Single(process.GetProperty("env").EnumerateArray()).GetString()!;
        const string prefix = "COMPAREMODELS_TRUSTED_SCRIPT=";
        Assert.StartsWith(prefix, entry);
        Assert.Equal(script, Encoding.UTF8.GetString(Convert.FromBase64String(entry[prefix.Length..])));
    }

    [Fact]
    public void ValidateArchiveAcceptsWorkspaceAndRejectsEscapingPaths()
    {
        MicroVmEvaluationRunner.ValidateArchive(Tar(("workspace/", null), ("workspace/sample.sh", "x")));
        Assert.Throws<IOException>(() => MicroVmEvaluationRunner.ValidateArchive(
            Tar(("workspace/", null), ("workspace/sample.sh", "x"), ("workspace/../evil", "x"))));
        Assert.Throws<IOException>(() => MicroVmEvaluationRunner.ValidateArchive(Tar(("workspace/", null))));
    }

    [Fact]
    public void BundleVerificationDetectsATamperedFile()
    {
        Assert.True(NvxBundle.Verify(NvxBundle.DefaultDirectory).Verified);
        string copy = Path.Combine(Path.GetTempPath(), $"nvx-bundle-{Guid.NewGuid():N}");
        try
        {
            CopyDirectory(NvxBundle.DefaultDirectory, copy);
            File.AppendAllText(Path.Combine(copy, "guest", "vmlinux.config"), "#tampered\n");
            var result = NvxBundle.Verify(copy);
            Assert.False(result.Verified);
            Assert.Contains("Hash mismatch: guest/vmlinux.config", result.Problems);
        }
        finally
        {
            Directory.Delete(copy, recursive: true);
        }
    }

    [Fact]
    public async Task WithoutTelemetryAcceptanceNoMxcOperationStarts()
    {
        var result = await new MicroVmEvaluationRunner().RunAsync(new(EvaluationSample.Correct), false);
        try
        {
            Assert.Equal(EvaluationOutcome.Blocked, result.Outcome);
            Assert.Null(result.ProjectArchivePath);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(result.EvidencePath));
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("nativeVersion").ValueKind);
        }
        finally
        {
            File.Delete(result.EvidencePath);
        }
    }

    [Theory]
    [Trait("Category", "WindowsIntegration")]
    [InlineData(EvaluationSample.Correct, EvaluationControl.None, EvaluationOutcome.Passed)]
    [InlineData(EvaluationSample.Incorrect, EvaluationControl.None, EvaluationOutcome.Failed)]
    [InlineData(EvaluationSample.Tampered, EvaluationControl.None, EvaluationOutcome.Failed)]
    [InlineData(EvaluationSample.Correct, EvaluationControl.MissingCheck, EvaluationOutcome.Unrunnable)]
    [InlineData(EvaluationSample.Correct, EvaluationControl.SubjectExit126, EvaluationOutcome.Failed)]
    [InlineData(EvaluationSample.Correct, EvaluationControl.Timeout, EvaluationOutcome.TimedOut)]
    [InlineData(EvaluationSample.Correct, EvaluationControl.Cancel, EvaluationOutcome.Cancelled)]
    internal async Task MicroVmControlsProduceDistinctOutcomes(
        EvaluationSample sample, EvaluationControl control, EvaluationOutcome expected)
    {
        RequireTelemetryApproval();
        var result = await new MicroVmEvaluationRunner().RunAsync(new(sample, control), true);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(result.EvidencePath));
        var root = json.RootElement;

        Assert.Empty(root.GetProperty("cleanupErrors").EnumerateArray());
        Assert.Equal(0, root.GetProperty("openVmmProcessesAfterCleanup").GetInt32());
        Assert.Equal("StaleId", root.GetProperty("staleIdRejection").GetString());
        Assert.True(expected == result.Outcome, $"{result.Outcome}: {result.Summary} ({result.EvidencePath})");
    }

    private static void RequireTelemetryApproval()
    {
        if (Environment.GetEnvironmentVariable("MXC_SPIKE_ACCEPT_REQUIRED_TELEMETRY") != "1")
            throw new InvalidOperationException(
                "Read the MXC telemetry disclosure and explicitly set MXC_SPIKE_ACCEPT_REQUIRED_TELEMETRY=1 before running integration tests.");
    }

    private static byte[] Tar(params (string Name, string? Content)[] entries)
    {
        using var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = new PaxTarEntry(content is null ? TarEntryType.Directory : TarEntryType.RegularFile, name);
                if (content is not null) entry.DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content));
                writer.WriteEntry(entry);
            }
        }
        return stream.ToArray();
    }

    private static void CopyDirectory(string source, string destination)
    {
        foreach (string directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(directory.Replace(source, destination, StringComparison.Ordinal));
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, file.Replace(source, destination, StringComparison.Ordinal));
    }
}
