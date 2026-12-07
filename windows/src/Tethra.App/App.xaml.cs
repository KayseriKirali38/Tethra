using Microsoft.UI.Xaml;

namespace Tethra.App;

public partial class App : Application
{
    private MainWindow? _window;

    internal static AppSettings Settings { get; } = AppSettings.Load();

    public App()
    {
        // Must happen before any resource lookup. "" = follow the Windows display language.
        if (Settings.Language.Length > 0)
            Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = Settings.Language;
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow(AppOptions.Parse(Environment.GetCommandLineArgs().Skip(1).ToArray()), Settings);
        _window.Activate();
    }
}
