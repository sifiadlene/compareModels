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
    public void CredentialInSelectedInstructionsIsRefusedWithoutEchoingTheInput()
    {
        const string credential = "synthetic-registered-secret";
        var settings = new AdvancedSdkSettings(Instructions: $"Prefer concise answers.\n{credential}");
        var failure = Assert.Throws<UnsafeDraftException>(() =>
        {
            settings.Validate(text => text.Contains(credential, StringComparison.Ordinal));
        });
        Assert.DoesNotContain(credential, failure.Message);
        Assert.DoesNotContain(credential, settings.ToString());
    }

    [Fact]
    public void ExplicitInstructionTextIsBoundedButDoesNotNormalizeNewlines()
    {
        foreach (var invalid in new[] { "", " \r\n\t", "first\0second", new string('a', 8193) })
        {
            Assert.Throws<ArgumentException>(() =>
            {
                new AdvancedSdkSettings(Instructions: invalid).Validate(_ => false);
            });
        }

        const string text = "first\r\n\tsecond\n";
        var selected = new AdvancedSdkSettings(Instructions: text);
        selected.Validate(_ => false);
        Assert.Equal(text, selected.Instructions);
        new AdvancedSdkSettings(Instructions: new string('a', 8192)).Validate(_ => false);
        new AdvancedSdkSettings().Validate(_ => throw new InvalidOperationException("No context supplied."));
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
        requested.Validate(_ => false);
        var restored = JsonSerializer.Deserialize<AdvancedSdkSettings>(JsonSerializer.Serialize(requested))!;

        Assert.True(requested.HasSameInputs(restored));
        Assert.True(requested.HasSameInputs(restored with { Options = [restored.Options[1], restored.Options[0]] }));
        Assert.False(requested.HasSameInputs(restored with { Options = [new(AdvancedSdkControl.ToolSearch, true), restored.Options[1]] }));
        Assert.False(requested.HasSameInputs(restored with { Options = [restored.Options[1]] }));
        Assert.False(requested.HasSameInputs(restored with { Instructions = "Use clear names." }));
        Assert.False(requested.HasSameInputs(null));
        Assert.True(new AdvancedSdkSettings(Options: []).HasSameInputs(null));
        Assert.True(new AdvancedSdkSettings().HasSameInputs(new AdvancedSdkSettings(Options: [])));
    }

    [Fact]
    public void UnscreenedOrSecretInstructionsCannotBeSerialized()
    {
        const string credential = "synthetic-registered-secret";
        var unscreened = new AdvancedSdkSettings(Instructions: $"Be brief. {credential}");
        AssertNotWritten(unscreened, credential);

        Assert.Throws<UnsafeDraftException>(() => unscreened.Validate(text => text.Contains(credential, StringComparison.Ordinal)));
        AssertNotWritten(unscreened, credential);

        var screened = new AdvancedSdkSettings(Instructions: "Be brief.");
        screened.Validate(_ => false);
        AssertNotWritten(screened with { Instructions = $"Be brief. {credential}" }, credential);
        AssertNotWritten(new { Nested = screened with { Instructions = credential } }, credential);
        Assert.Contains("Be brief.", JsonSerializer.Serialize(screened));
    }

    [Fact]
    public void RestoredInstructionsMustBeScreenedAgainBeforeTheyAreWrittenAgain()
    {
        var screened = new AdvancedSdkSettings(Instructions: "Be brief.");
        screened.Validate(_ => false);
        var restored = JsonSerializer.Deserialize<AdvancedSdkSettings>(JsonSerializer.Serialize(screened))!;

        Assert.Equal(screened, restored);
        Assert.Throws<UnsafeDraftException>(() => JsonSerializer.Serialize(restored));
        restored.Validate(_ => false);
        Assert.Equal(JsonSerializer.Serialize(screened), JsonSerializer.Serialize(restored));
    }

    [Fact]
    public void SettingsWithoutInstructionsSerializeWithoutScreening()
    {
        var options = new AdvancedSdkSettings(Options: [new(AdvancedSdkControl.Citations, true)]);
        var restored = JsonSerializer.Deserialize<AdvancedSdkSettings>(JsonSerializer.Serialize(options))!;
        Assert.True(options.HasSameInputs(restored));
        Assert.Equal("{}", JsonSerializer.Serialize(new AdvancedSdkSettings()));
    }

    [Theory]
    [InlineData("""{"Unknown":true}""")]
    [InlineData("""{"Instructions":1}""")]
    [InlineData("""[]""")]
    public void MalformedPersistedSettingsAreRefused(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<AdvancedSdkSettings>(json));

    private static void AssertNotWritten<T>(T value, string credential)
    {
        var failure = Assert.Throws<UnsafeDraftException>(() => JsonSerializer.Serialize(value));
        Assert.DoesNotContain(credential, failure.Message);
    }
}