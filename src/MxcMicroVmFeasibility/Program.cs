using Microsoft.Mxc.Sdk.V1;
using MxcMicroVmFeasibility;
using System.Text.Json;
using System.Text.Json.Serialization;
using WslContainerFeasibility;

const string Usage =
    "Usage: verify-bundle | identify --accept-required-telemetry | " +
    "<correct|incorrect|tampered> [missing-check|subject-exit-126|timeout|cancel] --accept-required-telemetry";

var json = new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

if (args is ["verify-bundle"])
{
    var bundle = NvxBundle.Verify(NvxBundle.DefaultDirectory);
    Console.WriteLine(JsonSerializer.Serialize(bundle, json));
    return bundle.Verified ? 0 : 1;
}

if (args is ["identify", "--accept-required-telemetry"])
{
    Console.WriteLine($"Native MXC: {MxcPlatform.NativeVersion}");
    Console.WriteLine($"MXC consent state (does not disable Required events): {MxcTelemetry.GetConsent()}");
    Console.WriteLine($"Optional telemetry policy: {MxcTelemetry.GetPolicy()}");
    Console.WriteLine(JsonSerializer.Serialize(MxcPlatform.GetPlatformSupport(), json));
    Console.WriteLine(JsonSerializer.Serialize(MxcPlatform.GetAvailableBackends(), json));
    Console.WriteLine(JsonSerializer.Serialize(NvxBundle.Verify(NvxBundle.DefaultDirectory), json));
    return 0;
}

if (args.Length is 2 or 3 && args[^1] == "--accept-required-telemetry"
    && Enum.TryParse<EvaluationSample>(args[0], ignoreCase: true, out var sample) && Enum.IsDefined(sample)
    && TryParseControl(args.Length == 3 ? args[1] : null, out var control))
{
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
    Console.CancelKeyPress += cancel;
    try
    {
        var result = await new MicroVmEvaluationRunner().RunAsync(new(sample, control), true, cancellation.Token);
        Console.WriteLine($"{result.Outcome}: {result.Summary}");
        Console.WriteLine($"Evidence: {result.EvidencePath}");
        Console.WriteLine($"Retained project archive (untrusted): {result.ProjectArchivePath ?? "unavailable"}");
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
        "missing-check" => EvaluationControl.MissingCheck,
        "subject-exit-126" => EvaluationControl.SubjectExit126,
        "timeout" => EvaluationControl.Timeout,
        "cancel" => EvaluationControl.Cancel,
        _ => (EvaluationControl)(-1)
    };
    return Enum.IsDefined(control);
}
