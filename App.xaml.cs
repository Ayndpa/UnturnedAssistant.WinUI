using Microsoft.UI.Xaml;
using UnturnedAssistant.WinUI.Services;

namespace UnturnedAssistant.WinUI;

public partial class App : Application
{
    public static MainWindow? MainWindowInstance { get; private set; }
    public static SettingsService Settings { get; } = new();
    public static ItemIndexService ItemIndex { get; } = new();
    public static LocalizationService Localization { get; } = new();
    public static AiTranslationService AiTranslation { get; } = new();
    public static TranslationProjectService TranslationProjects { get; } = new();
    public static SystemOptimizationService SystemOptimization { get; } = new();
    public static P2PHostService P2PHost { get; } = new();
    public static SteamWorkshopService Workshop { get; } = new();
    public static UpdateService Updater { get; } = new();
    public static UnityModelExtractor ModelExtractor { get; } = new();
    public static Direct3DModelRenderer ModelRenderer { get; } = new();
    public static IconThumbnailService IconThumbnails { get; } = new();

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            try
            {
                var logPath = Path.Combine(Settings.DataDirectory, "crash.log");
                File.AppendAllText(logPath, $"[{DateTime.Now:O}] {e.Exception}\n\n");
            }
            catch { }
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        MainWindowInstance = new MainWindow();
        MainWindowInstance.Activate();
    }
}
