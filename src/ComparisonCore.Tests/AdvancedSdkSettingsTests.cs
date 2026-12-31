using System.Collections.Immutable;
using System.Text.Json;
using Xunit;

namespace ComparisonCore.Tests;

public sealed class AdvancedSdkSettingsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RequestedControlRequiresVerifiedSupportForItsExactValue(bool requested)
    {
        var settings = new AdvancedSdkSettings(Options: [new(AdvancedSdkControl.ToolSearch, Enabled: requested)]);

        foreach (var support in new[] { ControlSupport.Experimental, ControlSupport.Unverified, ControlSupport.Unsupported })
        {
            var failure = Assert.Throws<ComparisonBlockedException>(() =>
            {
                settings.EnsureSupported((control, enabled) =>
                    control == AdvancedSdkControl.ToolSearch && enabled == requested ? support : ControlSupport.Verified);
            });
            Assert.Contains("ToolSearch", failure.Message);
            Assert.Contains(requested ? "enabled" : "disabled", failure.Message);
            Assert.Contains(support.ToString(), failure.Message);
        }

        settings.EnsureSupported((control, enabled) => control == AdvancedSdkControl.ToolSearch && enabled == requested
            ? ControlSupport.Verified : throw new InvalidOperationException("Unexpected option."));
    }

    [Fact]
    public void UnsetOptionsDoNotRequestCapabilities()
    {
        var unset = new AdvancedSdkSettings();
        unset.EnsureSupported((_, _) => throw new InvalidOperationException("No option should be checked."));
        (unset with { Options = [] }).EnsureSupported((_, _) => throw new InvalidOperationException("No option should be checked."));
    }

    [Theory]
    [InlineData(AdvancedSdkControl.Unspecified)]
    [InlineData((AdvancedSdkControl)100)]
    public void UnknownOrEmptyControlIsRefusedBeforeConsultingTheAdapter(AdvancedSdkControl control)
    {
        var settings = new AdvancedSdkSettings(Options: [new(control, Enabled: true)]);
        Assert.Throws<ArgumentException>(() =>
            settings.EnsureSupported((_, _) => throw new InvalidOperationException("Invalid control reached the adapter.")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DuplicateOrConflictingControlIsRefusedBeforeConsultingTheAdapter(bool secondValue)
    {
        var settings = new AdvancedSdkSettings(Options:
            [new(AdvancedSdkControl.Citations, Enabled: true), new(AdvancedSdkControl.Citations, secondValue)]);
        Assert.Throws<ArgumentException>(() =>
            settings.EnsureSupported((_, _) => throw new InvalidOperationException("Invalid options reached the adapter.")));
    }

    [Fact]
    public void ExplicitInstructionTextIsBoundedButDoesNotNormalizeNewlines()
    {
        foreach (var invalid in new[] { "", " \r\n\t", "first\0second", new string('a', 8193) })
        {
            Assert.Throws<ArgumentException>(() =>
            {
                new AdvancedSdkSettings(Instructions: invalid).Validate();
            });
        }

        const string text = "first\r\n\tsecond\n";
        var selected = new AdvancedSdkSettings(Instructions: text);
        selected.Validate();
        Assert.Equal(text, selected.Instructions);
        // Record printing (logs, diagnostics, a nested Configuration) never shows the selected text.
        Assert.DoesNotContain("second", selected.ToString());
        Assert.DoesNotContain("second", new Configuration("c", new(ModelStrategyKind.Fixed, "m"), [], [], [], Advanced: selected).ToString());
        new AdvancedSdkSettings(Instructions: new string('a', 8192)).Validate();
        new AdvancedSdkSettings().Validate();
    }

    [Fact]
    public void ExplicitInstructionTextIsRefusedUntilItsAdmissionIsVerified()
    {
        var settings = new AdvancedSdkSettings(Instructions: "Use clear names.");
        var failure = Assert.Throws<ComparisonBlockedException>(() =>
        {
            settings.EnsureSupported((_, _) => ControlSupport.Verified);
        });
        Assert.Contains("instructions", failure.Message);
        settings.EnsureSupported((_, _) => ControlSupport.Unsupported, instructionSupport: ControlSupport.Verified);
    }

    [Fact]
    public void SnapshotKeepsExplicitValuesAcrossSerializationAndIgnoresOptionOrder()
    {
        var requested = new AdvancedSdkSettings(
            [new(AdvancedSdkControl.ToolSearch, false), new(AdvancedSdkControl.FileTracking, true)], "Use clear names.\n");
        var restored = JsonSerializer.Deserialize<AdvancedSdkSettings>(JsonSerializer.Serialize(requested))!;

        Assert.True(requested.HasSameInputs(restored));
        Assert.True(requested.HasSameInputs(restored with { Options = [restored.Options[1], restored.Options[0]] }));
        Assert.False(requested.HasSameInputs(restored with { Options = [new(AdvancedSdkControl.ToolSearch, true), restored.Options[1]] }));
        Assert.False(requested.HasSameInputs(restored with { Options = [restored.Options[1]] }));
        Assert.False(requested.HasSameInputs(restored with { Instructions = "Use clear names." }));
        Assert.False(requested.HasSameInputs(null));
        Assert.True(new AdvancedSdkSettings(Options: []).HasSameInputs(null));
        Assert.True(new AdvancedSdkSettings().HasSameInputs(new AdvancedSdkSettings(Options: [])));
        Assert.Equal("{}", JsonSerializer.Serialize(new AdvancedSdkSettings()));
        Assert.True(new AdvancedSdkSettings().IsEmpty);
        Assert.True(new AdvancedSdkSettings(Options: []).IsEmpty);
        Assert.False(requested.IsEmpty);
        Assert.False(new AdvancedSdkSettings(Instructions: "x").IsEmpty);
    }

    [Fact]
    public void RuntimeControlsDecideEachRequestedValueAndMissingRowsAreUnverified()
    {
        ImmutableArray<ConfigurationControl> controls =
        [
            new("Tool search: off", ControlSupport.Verified, "Tool set checked.", Option: new(AdvancedSdkControl.ToolSearch, false)),
            new("Memory: off", ControlSupport.Unverified, "Requested off; suppression unverified.", Option: new(AdvancedSdkControl.Memory, false)),
            new("Memory: on", ControlSupport.Unsupported, "Not offered.", Option: new(AdvancedSdkControl.Memory, true)),
            new("Citations: on", ControlSupport.Experimental, "SDK experimental.", Option: new(AdvancedSdkControl.Citations, true)),
            new("Tool: view", ControlSupport.Verified, "Host-owned.", "view")
        ];

        new AdvancedSdkSettings([new(AdvancedSdkControl.ToolSearch, false)]).EnsureSupported(controls);
        new AdvancedSdkSettings().EnsureSupported([]);
        foreach (var (option, support) in new (AdvancedSdkOption, ControlSupport)[]
        {
            (new(AdvancedSdkControl.Memory, false), ControlSupport.Unverified),
            (new(AdvancedSdkControl.Memory, true), ControlSupport.Unsupported),
            (new(AdvancedSdkControl.Citations, true), ControlSupport.Experimental),
            (new(AdvancedSdkControl.Skills, false), ControlSupport.Unverified)
        })
        {
            var failure = Assert.Throws<ComparisonBlockedException>(() => new AdvancedSdkSettings([option]).EnsureSupported(controls));
            Assert.Contains(support.ToString(), failure.Message);
            Assert.Contains("No fallback", failure.Message);
        }

        var instructions = new AdvancedSdkSettings(Instructions: "Be brief.");
        Assert.Throws<ComparisonBlockedException>(() => instructions.EnsureSupported(controls));
        instructions.EnsureSupported([.. controls,
            new(AdvancedSdkSettings.InstructionsControl, ControlSupport.Verified, "Admitted.")]);
        Assert.Throws<ComparisonBlockedException>(() => instructions.EnsureSupported([.. controls,
            new(AdvancedSdkSettings.InstructionsControl, ControlSupport.Experimental, "Not verified.")]));
    }

    [Fact]
    public void ConflictingRuntimeRowsForOneValueAreTreatedAsUnverified()
    {
        var option = new AdvancedSdkOption(AdvancedSdkControl.ToolSearch, false);
        ImmutableArray<ConfigurationControl> conflicting =
        [
            new("Tool search: off", ControlSupport.Verified, "Tool set checked.", Option: option),
            new("Tool search: off (again)", ControlSupport.Unsupported, "Contradiction.", Option: option)
        ];
        Assert.Contains("Unverified", Assert.Throws<ComparisonBlockedException>(() =>
            new AdvancedSdkSettings([option]).EnsureSupported(conflicting)).Message);
    }
}
