using IsolatedCopilotRun;

string command = args.Length > 0 ? args[0] : "";
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

switch (command)
{
    case "prepare-comparison-image" when args.Length == 1:
    case "prepare-comparison-agent-image" when args.Length == 1:
        Environment.SetEnvironmentVariable(SdkRuntimeGate.GitHubTokenVariable, null);
        try
        {
            var image = command == "prepare-comparison-image"
                ? await ComparisonPreflight.PrepareImageAsync(Console.WriteLine, cancellation.Token)
                : await ComparisonPreflight.LoadAgentImageAsync(cacheOnly: false, cancellation.Token);
            Console.WriteLine($"Prepared image identity: {ComparisonPreflight.ImageIdentity(image)}");
            return 0;
        }
        catch (Exception exception) when (ComparisonPreflight.IsInfrastructure(exception)
            || exception is HttpRequestException or InvalidDataException or OperationCanceledException)
        {
            Console.Error.WriteLine($"Image preparation did not complete: {exception.Message}");
            return 1;
        }
    case "sdk-gate":
        return await SdkRuntimeGate.RunAsync(cancellation.Token);
    case "sdk-preflight" when args is [_, "--model", var selected]:
        return await SdkRuntimeGate.RunAsync(cancellation.Token, selected);
    case "sdk-run" when args is [_, "--model", var liveModel]:
        return await SdkRuntimeGate.RunSlugifyAsync(liveModel, cancellation.Token);
    default:
        Console.Error.WriteLine("Usage: IsolatedCopilotRun prepare-comparison-image");
        Console.Error.WriteLine("       IsolatedCopilotRun prepare-comparison-agent-image");
        Console.Error.WriteLine("       IsolatedCopilotRun sdk-gate");
        Console.Error.WriteLine("       IsolatedCopilotRun sdk-preflight --model <id>");
        Console.Error.WriteLine("       IsolatedCopilotRun sdk-run --model <id> (interactive, fixed slugify Task)");
        return 2;
}
