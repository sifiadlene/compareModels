using System.Collections.Immutable;

namespace ComparisonCore;

/// <summary>
/// Text forms of Configuration settings for editing and review. MCP servers are written one per line as
/// <c>name | allowed tools, comma-separated | command</c>; the command is split on whitespace with no shell quoting.
/// Parsed settings are validated by <see cref="ComparisonWorkflow"/> when saved.
/// </summary>
public static class ConfigurationText
{
    private const string McpLineShape = "name | allowed tools | command";

    private static readonly (TaskNetworkMode Mode, string Control)[] NetworkControls =
    [
        (TaskNetworkMode.Blocked, "Task network: blocked"),
        (TaskNetworkMode.Allowlisted, "Task network: allowlisted"),
        (TaskNetworkMode.Unrestricted, "Task network: unrestricted")
    ];

    /// <summary>Parses MCP server lines; blank text means no servers (the default).</summary>
    public static ImmutableArray<McpServerSettings> ParseMcpServers(string text)
    {
        var servers = ImmutableArray.CreateBuilder<McpServerSettings>();
        string[] lines = text.ReplaceLineEndings("\n").Split('\n');
        for (int index = 0; index < lines.Length; index++)
        {
            if (string.IsNullOrWhiteSpace(lines[index]))
            {
                continue;
            }
            string[] fields = lines[index].Split('|', StringSplitOptions.TrimEntries);
            string[] tools = fields.Length == 3 ? fields[1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) : [];
            string[] command = fields.Length == 3 ? fields[2].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) : [];
            if (fields.Length != 3 || fields[0].Length == 0 || tools.Length == 0 || command.Length == 0)
            {
                throw new ArgumentException($"MCP server line {index + 1} must be: {McpLineShape}.");
            }
            servers.Add(new(fields[0], [.. command], [.. tools]));
        }
        return servers.Count == 0 ? default : servers.ToImmutable();
    }

    public static string FormatMcpServers(ImmutableArray<McpServerSettings> servers) => servers.IsDefaultOrEmpty ? ""
        : string.Join("\n", servers.Select(server =>
            $"{server.Name} | {string.Join(", ", server.AllowedTools)} | {string.Join(' ', server.Command)}"));

    /// <summary>Each Task network policy and whether the runtime adapter verifies it; only verified ones may be selected.</summary>
    public static IReadOnlyList<(TaskNetworkMode Mode, bool Available)> NetworkModes(IEnumerable<ConfigurationControl> controls)
    {
        var verified = controls.Where(control => control.Support == ControlSupport.Verified).Select(control => control.Name)
            .ToHashSet(StringComparer.Ordinal);
        return [.. NetworkControls.Select(item => (item.Mode,
            item.Mode == TaskNetworkMode.Blocked || verified.Contains(item.Control)))];
    }

    public static bool IsVerified(IEnumerable<ConfigurationControl> controls, string name) =>
        controls.Any(control => control.Name == name && control.Support == ControlSupport.Verified);

    public static string Network(Configuration configuration) => configuration.TaskNetwork.ToString();

    public static string Web(Configuration configuration) => configuration.WebTools ? "On" : "Off";

    public static string Mcp(Configuration configuration) => configuration.McpServers.IsDefaultOrEmpty ? "None"
        : string.Join("\n", configuration.McpServers.Select(server =>
            $"{server.Name}: {string.Join(", ", server.AllowedTools)} ({string.Join(' ', server.Command)})"));

    /// <summary>
    /// The advanced SDK values whose every runtime row is Verified, once each in control order; only these may be selected.
    /// Like <see cref="AdvancedSdkSettings.EnsureSupported(IEnumerable{ConfigurationControl})"/>, conflicting rows are not Verified.
    /// </summary>
    public static IReadOnlyList<AdvancedSdkOption> AdvancedOptions(IEnumerable<ConfigurationControl> controls) =>
        [.. controls.Where(control => control.Option is not null).GroupBy(control => control.Option!.Value)
            .Where(group => group.All(control => control.Support == ControlSupport.Verified)).Select(group => group.Key)
            .OrderBy(option => option.Control).ThenBy(option => option.Enabled)];

    public static string Describe(AdvancedSdkOption option) => option.Control switch
    {
        AdvancedSdkControl.AgentDelegation => "Agent delegation",
        AdvancedSdkControl.ToolSearch => "Tool search",
        AdvancedSdkControl.ContextManagement => "Context management",
        AdvancedSdkControl.FileTracking => "File tracking",
        var control => control.ToString()
    } + (option.Enabled ? " on" : " off");

    /// <summary>The explicit advanced requests; instruction text is summarized by length, never shown.</summary>
    public static string Advanced(Configuration configuration) => configuration.Advanced is not { IsEmpty: false } advanced
        ? "None requested"
        : string.Join(", ", (advanced.Options.IsDefault ? [] : advanced.Options).OrderBy(option => option.Control).Select(Describe)
            .Concat(advanced.Instructions is { } text ? [$"selected instructions ({text.Length} characters)"] : []));
}
