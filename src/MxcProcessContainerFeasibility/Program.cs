using Microsoft.Mxc.Sdk.V1;
using MxcProcessContainerFeasibility;
using System.Text.Json;
using System.Text.Json.Serialization;
using WslContainerFeasibility;

const string Usage =
    "Usage: identify --accept-required-telemetry | " +
    "<correct|incorrect|tampered> [missing-command|subject-exit-nonzero|timeout|cancel|retention-failure] " +
    "[--toolchain cmd|powershell|git|dotnet] [--ui-enabled] --accept-required-telemetry";

var json = new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

if (args is ["identify", "--accept-required-telemetry"])
{
    Console.WriteLine($"Native MXC: {MxcPlatform.NativeVersion}");
    Console.WriteLine($"MXC consent state (does not disable Required events): {MxcTelemetry.GetConsent()}");
    Console.WriteLine($"Optional telemetry policy: {MxcTelemetry.GetPolicy()}");
    Console.WriteLine(JsonSerializer.Serialize(MxcPlatform.GetPlatformSupport(), json));
    Console.WriteLine(JsonSerializer.Serialize(MxcPlatform.GetAvailableBackends(), json));
    return 0;
}

var rest = args.ToList();
bool uiEnabled = rest.Remove("--ui-enabled");
var toolchain = Toolchain.Cmd;
int toolchainFlag = rest.IndexOf("--toolchain");
bool toolchainValid = true;
if (toolchainFlag >= 0)
{
    toolchainValid = toolchainFlag + 1 < rest.Count
                     && Enum.TryParse(rest[toolchainFlag + 1], ignoreCase: true, out toolchain) && Enum.IsDefined(toolchain);
    rest.RemoveRange(toolchainFlag, Math.Min(2, rest.Count - toolchainFlag));
}

if (toolchainValid && rest.Count is 2 or 3 && rest[^1] == "--accept-required-telemetry"
    && Enum.TryParse<EvaluationSample>(rest[0], ignoreCase: true, out var sample) && Enum.IsDefined(sample)
    && TryParseControl(rest.Count == 3 ? rest[1] : null, out var control))
{
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
    Console.CancelKeyPress += cancel;
    try
    {
        TimeSpan? limit = control == EvaluationControl.Timeout ? TimeSpan.FromSeconds(5) : null;
        var result = await new ProcessContainerEvaluationRunner()
            .RunAsync(new(sample, control, limit, toolchain, uiEnabled), true, cancellation.Token);
        Console.WriteLine($"{result.Outcome}: {result.Summary}");
        Console.WriteLine($"Evidence: {result.EvidencePath}");
        Console.WriteLine($"Retained workspace archive (untrusted): {result.WorkspaceArchivePath ?? "unavailable"}");
        return result.Outcome == EvaluationOutcome.Passed ? 0 : 1;
    }
    finally
    {
        Console.CancelKeyPress -= cancel;
    }
}

Console.Error.WriteLine(Usage);
return 2;

static bool TryParseControl(string? value, out EvaluationControl control)
{
    control = value switch
    {
        null => EvaluationControl.None,
        "missing-command" => EvaluationControl.MissingCommand,
        "subject-exit-nonzero" => EvaluationControl.SubjectExitNonZero,
        "timeout" => EvaluationControl.Timeout,
        "cancel" => EvaluationControl.Cancel,
        "retention-failure" => EvaluationControl.RetentionFailure,
        _ => (EvaluationControl)(-1)
    };
    return Enum.IsDefined(control);
}
