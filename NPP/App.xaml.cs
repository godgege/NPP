using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using NPP.Configuration;
using NPP.Helpers;
using NPP.Models;
using NPP.Nodes;
using NPP.Nodes.V2rayN;
using NPP.Routing;
using NPP.Services;
using NPP.ViewModels;
using NPP.Views;
using Serilog;

namespace NPP;

public partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = null!;
    public static MainWindow MainWindow { get; private set; } = null!;
    public static ApplicationState State { get; private set; } = null!;
    public static UiLogSink? UiLogSink { get; private set; }
    private CancellationTokenSource? _activationListenerCts;

    public App()
    {
        InitializeComponent();
        var executable = Environment.ProcessPath ?? System.Reflection.Assembly.GetExecutingAssembly().Location;
        var applicationDirectory = Path.GetDirectoryName(executable) ?? Environment.CurrentDirectory;
        Environment.CurrentDirectory = applicationDirectory;
        var dataDirectory = Configuration.ApplicationData.Resolve(applicationDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        State = new ApplicationState(applicationDirectory, executable, dataDirectory);
        Services = ConfigureServices();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            await Task.Run(() => Configuration.ApplicationData.Prepare(State.ApplicationDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));
            InitializeLogging();
            await Services.GetRequiredService<SettingsStore>().LoadAsync();
            if (!State.Settings.Language.Equals("System", StringComparison.OrdinalIgnoreCase))
                Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = State.Settings.Language;
            try { Services.GetRequiredService<StartupRegistrationService>().Reconcile(State.Settings.RunAtStartup); }
            catch (Exception exception) { Log.Warning(exception, "Unable to reconcile the Windows startup task"); }
        }
        catch (Exception exception)
        {
            if (UiLogSink is null)
            {
                try { InitializeLogging(); }
                catch { /* The original failure is retained when the data directory cannot be written. */ }
            }
            Log.Fatal(exception, "NPP startup initialization failed");
            Environment.Exit(-1);
            return;
        }

        MainWindow = new MainWindow();
        if (State.Settings.MinimizeWhenStarted) MainWindow.MinimizeToTray();
        else MainWindow.Activate();
        StartActivationListener();
        try { await MainWindow.RunStartupActionsAsync(); }
        catch (Exception exception)
        {
            Log.Error(exception, "Startup actions failed");
            MainWindow.ShowNotification($"启动操作失败：{exception.Message}", isInfo: false);
        }
    }

    private void StartActivationListener()
    {
        var cancellation = new CancellationTokenSource();
        _activationListenerCts = cancellation;
        MainWindow.Closed += (_, _) => { cancellation.Cancel(); _activationListenerCts = null; };
        _ = Task.Run(() =>
        {
            var handles = new[] { Program.ActivationEvent, cancellation.Token.WaitHandle };
            while (WaitHandle.WaitAny(handles) == 0)
                MainWindow.DispatcherQueue.TryEnqueue(MainWindow.ActivateFromSecondaryInstance);
        });
    }

    private static IServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton(State);
        services.AddSingleton<SettingsStore>();
        services.AddSingleton<IRoutingBackend>(_ => new NativeProcessRedirector(State.ApplicationDirectory,
            Path.Combine(State.DataDirectory, "clients")));
        services.AddSingleton<ProcessRouter>();
        services.AddSingleton<RoutingManager>();
        var dispatcher = SynchronizationContext.Current
            ?? throw new InvalidOperationException("Node clients must be configured on the UI thread.");
        services.AddSingleton(new NodeClientPaths(State.ApplicationDirectory, State.DataDirectory));
        services.AddSingleton<V2rayNUpdateService>();
        services.AddSingleton(provider => new EmbeddedV2rayNService(
            provider.GetRequiredService<NodeClientPaths>(), provider.GetRequiredService<V2rayNUpdateService>(), dispatcher));
        services.AddSingleton<ProxyConnectivityService>();
        services.AddSingleton<VelopackUpdateService>();
        services.AddSingleton<StartupRegistrationService>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<IAppDiscoveryService, AppDiscoveryService>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<LogViewModel>();
        services.AddSingleton<INavigationService, NavigationService>();
        return services.BuildServiceProvider();
    }

    private static void InitializeLogging()
    {
        var logPath = Path.Combine(State.DataDirectory, ApplicationState.LogFile);
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        UiLogSink = new UiLogSink();
        Log.Logger = new LoggerConfiguration().MinimumLevel.Debug()
            .WriteTo.Async(writer => writer.File(logPath, outputTemplate: ApplicationState.LogTemplate,
                rollingInterval: RollingInterval.Day))
            .WriteTo.Sink(UiLogSink).CreateLogger();
        StdoutRedirector.StartRedirecting();
    }
}
