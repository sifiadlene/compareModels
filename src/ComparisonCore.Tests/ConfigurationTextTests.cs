using System.Collections.Immutable;
using ComparisonCore;
using Xunit;

namespace ComparisonCore.Tests;

public sealed class ConfigurationTextTests
{
    [Fact]
    public void McpServerLines_RoundTripNameToolsAndCommand()
    {
        var servers = ConfigurationText.ParseMcpServers(
            "notes | read_note, list_notes | python3 tools/notes.py --verbose\r\n\n  search|find|  /usr/bin/search-mcp  \n");

        Assert.Equal(2, servers.Length);
        Assert.Equal(("notes", "python3 tools/notes.py --verbose", "read_note,list_notes"),
            (servers[0].Name, string.Join(' ', servers[0].Command), string.Join(',', servers[0].AllowedTools)));
        Assert.Equal(("search", "/usr/bin/search-mcp", "find"),
            (servers[1].Name, string.Join(' ', servers[1].Command), string.Join(',', servers[1].AllowedTools)));
        Assert.All(servers, server => Assert.Null(server.Contract));
        Assert.Equal("notes | read_note, list_notes | python3 tools/notes.py --verbose\nsearch | find | /usr/bin/search-mcp",
            ConfigurationText.FormatMcpServers(servers));
        Assert.Equal(servers.Select(server => server.Name),
            ConfigurationText.ParseMcpServers(ConfigurationText.FormatMcpServers(servers)).Select(server => server.Name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n\r\n ")]
    public void McpServerLines_BlankMeansNoServers(string text)
    {
        Assert.True(ConfigurationText.ParseMcpServers(text).IsDefault);
        Assert.Equal("", ConfigurationText.FormatMcpServers(default));
        Assert.Equal("", ConfigurationText.FormatMcpServers([]));
    }

    [Theory]
    [InlineData("notes python3 notes.py", 1)]
    [InlineData("notes | read_note", 1)]
    [InlineData("notes | read_note | python3 | extra", 1)]
    [InlineData("a | t | cmd\nnotes | | python3 notes.py", 2)]
    [InlineData("a | t | cmd\n\nnotes | read_note |   ", 3)]
    [InlineData(" | read_note | python3 notes.py", 1)]
    public void McpServerLines_RefuseIncompleteLinesWithTheirNumber(string text, int line)
    {
        var refusal = Assert.Throws<ArgumentException>(() => ConfigurationText.ParseMcpServers(text));

        Assert.Contains($"line {line}", refusal.Message);
        Assert.Contains("name | allowed tools | command", refusal.Message);
    }

    [Fact]
    public void NetworkModes_OfferOnlyVerifiedPolicies()
    {
        ImmutableArray<ConfigurationControl> controls =
        [
            new("Task network: blocked", ControlSupport.Verified, "enforced"),
            new("Task network: allowlisted", ControlSupport.Unsupported, "not enforceable"),
            new("Task network: unrestricted", ControlSupport.Experimental, "not verified")
        ];

        Assert.Equal<(TaskNetworkMode, bool)>([(TaskNetworkMode.Blocked, true), (TaskNetworkMode.Allowlisted, false), (TaskNetworkMode.Unrestricted, false)],
            ConfigurationText.NetworkModes(controls));
        // Without the adapter's controls nothing but the default is offered.
        Assert.Equal<(TaskNetworkMode, bool)>([(TaskNetworkMode.Blocked, true), (TaskNetworkMode.Allowlisted, false), (TaskNetworkMode.Unrestricted, false)],
            ConfigurationText.NetworkModes([]));
        Assert.True(ConfigurationText.IsVerified(controls, "Task network: blocked"));
        Assert.False(ConfigurationText.IsVerified(controls, "Task network: unrestricted"));
        Assert.False(ConfigurationText.IsVerified(controls, "Web tools"));
    }

    [Fact]
    public void AdvancedOptions_OfferOnlyVerifiedValuesOnceInControlOrder()
    {
        ImmutableArray<ConfigurationControl> controls =
        [
            new("Tool search: off", ControlSupport.Verified, "set", Option: new(AdvancedSdkControl.ToolSearch, false)),
            new("Memory: on", ControlSupport.Unsupported, "no", Option: new(AdvancedSdkControl.Memory, true)),
            new("Memory: off", ControlSupport.Unverified, "requested", Option: new(AdvancedSdkControl.Memory, false)),
            new("Agent delegation: off", ControlSupport.Verified, "checked", Option: new(AdvancedSdkControl.AgentDelegation, false)),
            new("Agent delegation: off again", ControlSupport.Verified, "checked", Option: new(AdvancedSdkControl.AgentDelegation, false)),
            new("Citations: on", ControlSupport.Experimental, "sdk", Option: new(AdvancedSdkControl.Citations, true)),
            new(AdvancedSdkSettings.InstructionsControl, ControlSupport.Verified, "admitted"),
            new("Tool: view", ControlSupport.Verified, "host", "view")
        ];

        Assert.Equal([new(AdvancedSdkControl.AgentDelegation, false), new AdvancedSdkOption(AdvancedSdkControl.ToolSearch, false)],
            ConfigurationText.AdvancedOptions(controls));
        Assert.Empty(ConfigurationText.AdvancedOptions([]));
        // A value with any non-Verified row is never offered, matching EnsureSupported.
        Assert.Empty(ConfigurationText.AdvancedOptions([
            new("Tool search: off", ControlSupport.Verified, "checked", Option: new(AdvancedSdkControl.ToolSearch, false)),
            new("Tool search: off (contradicted)", ControlSupport.Unverified, "no", Option: new(AdvancedSdkControl.ToolSearch, false))]));
        Assert.Equal("Memory off", ConfigurationText.Describe(new AdvancedSdkOption(AdvancedSdkControl.Memory, false)));
        Assert.Equal("Agent delegation on", ConfigurationText.Describe(new AdvancedSdkOption(AdvancedSdkControl.AgentDelegation, true)));
    }

    [Fact]
    public void Advanced_SummarizesExplicitRequestsWithoutInstructionText()
    {
        var plain = new Configuration("a", new(ModelStrategyKind.Fixed, "m"), ["view"], [], []);
        Assert.Equal("None requested", ConfigurationText.Advanced(plain));
        Assert.Equal("None requested", ConfigurationText.Advanced(plain with { Advanced = new() }));
        var requested = plain with
        {
            Advanced = new([new(AdvancedSdkControl.ToolSearch, false), new(AdvancedSdkControl.Memory, false)], "Private text")
        };
        Assert.Equal("Memory off, Tool search off, selected instructions (12 characters)", ConfigurationText.Advanced(requested));
    }

    [Fact]
    public void Describe_SummarizesNetworkWebAndMcpSettings()
    {
        var plain = new Configuration("a", new(ModelStrategyKind.Fixed, "m"), ["view"], [], []);
        var mcp = plain with
        {
            McpServers = [new("notes", ["python3", "notes.py"], ["read_note"], new string('a', 64))],
            WebTools = true,
            TaskNetwork = TaskNetworkMode.Allowlisted
        };

        Assert.Equal(("Blocked", "Off", "None"), (ConfigurationText.Network(plain), ConfigurationText.Web(plain),
            ConfigurationText.Mcp(plain)));
        Assert.Equal(("Allowlisted", "On", "notes: read_note (python3 notes.py)"),
            (ConfigurationText.Network(mcp), ConfigurationText.Web(mcp), ConfigurationText.Mcp(mcp)));
    }
}
