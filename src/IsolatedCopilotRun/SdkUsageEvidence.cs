using System.Text.Json;
using Microsoft.Copilot;

namespace IsolatedCopilotRun;

internal sealed class SdkUsageEvidence(EvidenceStore evidence)
{
    private readonly Lock _gate = new();
    private string? _failureKind;

    public void Record(SessionEvent sessionEvent)
    {
#pragma warning disable MCPSDK001 // The pinned SDK's Auto resolution event is evaluation-only.
        if (sessionEvent is not (AssistantUsageEvent or SessionAutoModeResolvedEvent or SessionUsageCheckpointEvent))
#pragma warning restore MCPSDK001
        {
            return;
        }

        using (_gate.EnterScope())
        {
            try
            {
                evidence.AppendLine("usage.jsonl", sessionEvent.ToJson());
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                SecretLeakException or JsonException or NotSupportedException or ArgumentException)
            {
                // The SDK logs callback exceptions instead of propagating them to the session owner.
                _failureKind ??= exception.GetType().Name;
            }
        }
    }

    public void ThrowIfFailed()
    {
        using (_gate.EnterScope())
        {
            if (_failureKind is not null)
            {
                throw new InvalidOperationException($"SDK usage evidence could not be recorded ({_failureKind}).");
            }
        }
    }
}
