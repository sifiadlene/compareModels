using ComparisonCore;
using IsolatedCopilotRun;
using Microsoft.UI.Xaml;

namespace CompareModels.WinUI;

public partial class App : Application
{
    private Window? _window;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        string history = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "compareModels", "Comparisons");
        var preflight = ComparisonPreflight.FromEnvironment();
        var runtime = new ComparisonRunAdapter(preflight);
        _window = new MainWindow(() => new ComparisonWorkflow(history, runtime, runtime, preflight));
        _window.Activate();
    }
}
