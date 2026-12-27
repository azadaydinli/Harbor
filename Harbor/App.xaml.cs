using Microsoft.UI.Xaml;

namespace Harbor;

public partial class App : Application
{
    private MainWindow? _window;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        ChatProcessor.RemoveLeftovers();
        _window = new MainWindow();
        _window.Activate();
    }
}
