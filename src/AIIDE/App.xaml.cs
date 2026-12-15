using Microsoft.UI.Xaml;

namespace AIIDE;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        var webViewDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AIIDE",
            "WebView2");
        Directory.CreateDirectory(webViewDataDir);
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", webViewDataDir);

        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();
    }
}
