using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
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
/// <remarks>Instructions are written only after <see cref="Validate"/> screened that exact text.</remarks>
[JsonConverter(typeof(AdvancedSdkSettingsConverter))]
public sealed record AdvancedSdkSettings(ImmutableArray<AdvancedSdkOption> Options = default, string? Instructions = null)
{
    public const int MaxInstructionLength = 8192;

    private static readonly ConditionalWeakTable<AdvancedSdkSettings, string> Screened = new();

    internal bool InstructionsScreened => Instructions is null
        || Screened.TryGetValue(this, out var screened) && string.Equals(screened, Instructions, StringComparison.Ordinal);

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
            Screened.AddOrUpdate(this, text);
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

internal sealed class AdvancedSdkSettingsConverter : JsonConverter<AdvancedSdkSettings>
{
    public override AdvancedSdkSettings Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Advanced SDK settings must be a JSON object.");
        }
        ImmutableArray<AdvancedSdkOption> controls = default;
        string? instructions = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string name = reader.GetString()!;
            reader.Read();
            switch (name)
            {
                case nameof(AdvancedSdkSettings.Options):
                    controls = JsonSerializer.Deserialize<ImmutableArray<AdvancedSdkOption>>(ref reader, options);
                    break;
                case nameof(AdvancedSdkSettings.Instructions) when reader.TokenType == JsonTokenType.String:
                    instructions = reader.GetString();
                    break;
                default:
                    throw new JsonException("Advanced SDK settings contain an unknown or malformed property.");
            }
        }
        return new AdvancedSdkSettings(controls, instructions);
    }

    public override void Write(Utf8JsonWriter writer, AdvancedSdkSettings value, JsonSerializerOptions options)
    {
        if (!value.InstructionsScreened)
        {
            throw new UnsafeDraftException("Selected instructions were not screened for the configured Copilot credential, so they were not written.");
        }
        writer.WriteStartObject();
        if (!value.Options.IsDefaultOrEmpty)
        {
            writer.WritePropertyName(nameof(AdvancedSdkSettings.Options));
            JsonSerializer.Serialize(writer, value.Options, options);
        }
        if (value.Instructions is { } text)
        {
            writer.WriteString(nameof(AdvancedSdkSettings.Instructions), text);
        }
        writer.WriteEndObject();
    }
}