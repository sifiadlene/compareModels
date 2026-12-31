using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace ComparisonCore;

public enum AdvancedSdkControl
{
    Unspecified,
    Memory,
    Skills,
    AgentDelegation,
    Retrieval,
    ToolSearch,
    ContextManagement,
    Citations,
    Telemetry,
    FileTracking
}

public readonly record struct AdvancedSdkOption(AdvancedSdkControl Control, bool Enabled);

/// <summary>Explicit requests only. Omitted options do not opt in or claim a verified restriction.</summary>
public sealed record AdvancedSdkSettings(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<AdvancedSdkOption> Options = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Instructions = null)
{
    public const int MaxInstructionLength = 8192;

    public void Validate(Func<string, bool> containsCredential)
    {
        ValidateOptions();
        if (Instructions is { } text)
        {
            if (containsCredential(text))
            {
                throw new UnsafeDraftException("The selected instructions contain the configured Copilot credential.");
            }
            if (string.IsNullOrWhiteSpace(text) || text.Length > MaxInstructionLength
                || text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            {
                throw new ArgumentException($"Supply 1 to {MaxInstructionLength} characters of non-blank instruction text "
                    + "without control characters other than line breaks and tabs.");
            }
        }
    }

    private void ValidateOptions()
    {
        var seen = new HashSet<AdvancedSdkControl>();
        foreach (var option in Options.IsDefault ? [] : Options)
        {
            if (option.Control == AdvancedSdkControl.Unspecified || !Enum.IsDefined(option.Control))
            {
                throw new ArgumentException("Choose a defined advanced SDK control.");
            }
            if (!seen.Add(option.Control))
            {
                throw new ArgumentException($"Specify {option.Control} at most once.");
            }
        }
    }

    public void EnsureSupported(Func<AdvancedSdkControl, bool, ControlSupport> getSupport,
        ControlSupport instructionSupport = ControlSupport.Unverified)
    {
        ValidateOptions();
        if (Instructions is not null && instructionSupport != ControlSupport.Verified)
        {
            throw new ComparisonBlockedException($"Selected instructions are {instructionSupport} for this strategy. "
                + "No fallback was selected.");
        }
        foreach (var option in Options.IsDefault ? [] : Options)
        {
            var support = getSupport(option.Control, option.Enabled);
            if (support != ControlSupport.Verified)
            {
                string value = option.Enabled ? "enabled" : "disabled";
                throw new ComparisonBlockedException(
                    $"The Configuration requests {option.Control} {value}, which is {support} for this strategy. No fallback was selected.");
            }
        }
    }

    public bool HasSameInputs(AdvancedSdkSettings? other) =>
        string.Equals(Instructions, other?.Instructions, StringComparison.Ordinal)
        && Ordered(Options).SequenceEqual(Ordered(other?.Options ?? default));

    private static IEnumerable<AdvancedSdkOption> Ordered(ImmutableArray<AdvancedSdkOption> options) =>
        (options.IsDefault ? [] : options).OrderBy(option => option.Control);

    public override string ToString() => nameof(AdvancedSdkSettings);
}
