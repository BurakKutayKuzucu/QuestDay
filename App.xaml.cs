using System.Threading;
using System.Windows;

namespace QuestDay;

public partial class App : System.Windows.Application
{
    private const string MutexName = "QuestDay_SingleInstance_Mutex_v1";
    private const string WakeEventName = "QuestDay_WakeUp_Event_v1";

    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private EventWaitHandle? _wakeEvent;
    private Thread? _wakeListenerThread;
    private volatile bool _isShuttingDown;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Guard against C:\Windows\System32 WorkingDirectory when launched by Windows Startup
        try { Environment.CurrentDirectory = AppContext.BaseDirectory; } catch { }

        _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            // Signal the already-running instance to show & come forward
            try
            {
                using var existingWake = EventWaitHandle.OpenExisting(WakeEventName);
                existingWake.Set();
            }
            catch
            {
                // Ignore if wake event is not ready
            }

            Shutdown();
            return;
        }

        _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);

        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        mainWindow.Show();

        _wakeListenerThread = new Thread(() =>
        {
            while (!_isShuttingDown)
            {
                if (_wakeEvent.WaitOne(500) && !_isShuttingDown)
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (!_isShuttingDown && mainWindow.IsLoaded)
                            mainWindow.BringToUserAttention();
                    });
                }
            }
        })
        {
            IsBackground = true,
            Name = "QuestDayWakeListener"
        };
        _wakeListenerThread.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _isShuttingDown = true;
        try { _wakeEvent?.Set(); } catch { }
        try { _wakeEvent?.Dispose(); } catch { }
        try { if (_ownsMutex) _singleInstanceMutex?.ReleaseMutex(); } catch { }
        try { _singleInstanceMutex?.Dispose(); } catch { }
        base.OnExit(e);
        Environment.Exit(0);
    }
}
