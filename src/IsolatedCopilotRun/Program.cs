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
    case "sdk-gate":
        return await SdkRuntimeGate.RunAsync(cancellation.Token);
    case "sdk-preflight" when args is [_, "--model", var selected]:
        return await SdkRuntimeGate.RunAsync(cancellation.Token, selected);
    case "sdk-run" when args is [_, "--model", var liveModel]:
        return await SdkRuntimeGate.RunSlugifyAsync(liveModel, cancellation.Token);
    default:
        Console.Error.WriteLine("Usage: IsolatedCopilotRun sdk-gate");
        Console.Error.WriteLine("       IsolatedCopilotRun sdk-preflight --model <id>");
        Console.Error.WriteLine("       IsolatedCopilotRun sdk-run --model <id> (interactive, fixed slugify Task)");
        return 2;
}
