using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppLifecycle;
using NPP.Configuration;
using NPP.Crash;
using NPP.Services;
using Serilog;

namespace NPP;

public static class Program
{
    private const string SingleInstanceMutexName = @"Local\NPP.SingleInstance";
    private const string ActivationEventName = @"Local\NPP.Activate";

    private static Mutex? _singleInstanceMutex;

    public static bool IsStartupLaunch { get; private set; }

    public static EventWaitHandle ActivationEvent { get; private set; } = null!;

    [STAThread]
    public static void Main(string[] args)
    {
        CrashReporter.RegisterProcessHandler();
        IsStartupLaunch = args.Any(arg => arg.Equals(StartupRegistrationService.StartupArgument, StringComparison.OrdinalIgnoreCase));

        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            try
            {
                using var activationEvent = EventWaitHandle.OpenExisting(ActivationEventName);
                activationEvent.Set();
            }
            catch (WaitHandleCannotBeOpenedException)
            {
            }

            _singleInstanceMutex.Dispose();
            return;
        }

        ActivationEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivationEventName);
        WinRT.ComWrappersSupport.InitializeComWrappers();

        try
        {
            if (PackageInstallation.HasIdentity)
                IsStartupLaunch |= AppInstance.GetCurrent().GetActivatedEventArgs().Kind == ExtendedActivationKind.StartupTask;
            Microsoft.UI.Xaml.Application.Start(p =>
            {
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                _ = new App();
            });
        }
        finally
        {
            Log.CloseAndFlush();
            ActivationEvent.Dispose();
            _singleInstanceMutex.ReleaseMutex();
            _singleInstanceMutex.Dispose();
        }
    }
}
