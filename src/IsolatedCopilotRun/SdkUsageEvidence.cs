using System.Text.Json;
using Microsoft.Copilot;

namespace IsolatedCopilotRun;

internal sealed class SdkUsageEvidence(EvidenceStore evidence, string? expectedModel = null)
{
    private readonly Lock _gate = new();
    private string? _failureKind;
    private bool _matchingModel;
    private bool _contradictedModel;
    private int _modelCalls;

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
                _modelCalls += sessionEvent is AssistantUsageEvent ? 1 : 0;
                evidence.AppendLine("usage.jsonl", sessionEvent.ToJson());
                if (expectedModel is not null)
                {
                    if (sessionEvent is AssistantUsageEvent { Data.Model: { Length: > 0 } model })
                    {
                        _matchingModel |= model == expectedModel;
                        _contradictedModel |= model != expectedModel;
                    }
#pragma warning disable MCPSDK001
                    _contradictedModel |= sessionEvent is SessionAutoModeResolvedEvent;
#pragma warning restore MCPSDK001
                }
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

    /// <summary>The number of model-call usage events observed, whether or not they could be recorded.</summary>
    internal int ModelCalls
    {
        get
        {
            using (_gate.EnterScope())
            {
                return _modelCalls;
            }
        }
    }

    internal (bool Matched, bool Contradicted) ModelObservation()
    {
        using (_gate.EnterScope())
        {
            return (_matchingModel, _contradictedModel);
        }
    }
}
