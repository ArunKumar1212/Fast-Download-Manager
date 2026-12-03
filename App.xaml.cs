using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using FastDownloadManager.Models;
using FastDownloadManager.Services;

namespace FastDownloadManager;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Global\FastDownloadManager_SingleInstance";
    private const int StandardInputHandle = -10;
    private const int StandardOutputHandle = -11;
    private const uint FileTypePipe = 3;
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activationEvent;
    private RegisteredWaitHandle? _activationWait;
    private bool _ownsMutex;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        if (HasArgument(e.Args, "--register-browsers"))
        {
            RunBrowserRegistrationCommand(register: true);
            return;
        }
        if (HasArgument(e.Args, "--unregister-browsers"))
        {
            RunBrowserRegistrationCommand(register: false);
            return;
        }

        bool nativeMessagingLaunch = HasArgument(e.Args, "--native-messaging-host") || HasNativeMessagingPipes();
        if (!TryAcquireSingleInstanceMutex())
        {
            if (nativeMessagingLaunch)
                await HandleSecondaryNativeMessagingLaunchAsync();
            else
                SignalExistingInstance();
            Shutdown();
            return;
        }

        StartActivationListener();
        if (nativeMessagingLaunch)
        {
            await HandlePrimaryNativeMessagingLaunchAsync();
            return;
        }

        LaunchMainWindow();
    }

    private bool TryAcquireSingleInstanceMutex()
    {
        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (createdNew)
        {
            _ownsMutex = true;
            return true;
        }

        try
        {
            _ownsMutex = _singleInstanceMutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            _ownsMutex = true;
        }
        return _ownsMutex;
    }

    private void StartActivationListener()
    {
        _activationEvent = new EventWaitHandle(
            initialState: false,
            EventResetMode.AutoReset,
            NativeMessagingHost.ActivationEventName);
        _activationWait = ThreadPool.RegisterWaitForSingleObject(
            _activationEvent,
            static (state, timedOut) =>
            {
                if (!timedOut && state is App app)
                    app.Dispatcher.BeginInvoke(new Action(app.ActivateMainWindow));
            },
            this,
            Timeout.Infinite,
            executeOnlyOnce: false);
    }

    private async Task HandlePrimaryNativeMessagingLaunchAsync()
    {
        using Stream input = Console.OpenStandardInput();
        using Stream output = Console.OpenStandardOutput();
        BrowserDownloadRequest? request;
        try
        {
            request = await NativeMessagingHost.ReadRequestAsync(input);
        }
        catch (Exception ex)
        {
            await TryWriteNativeResponseAsync(output, new { accepted = false, error = ex.Message });
            Shutdown(1);
            return;
        }

        if (request == null)
        {
            Shutdown();
            return;
        }

        MainWindow window = LaunchMainWindow();
        try
        {
            await window.QueueBrowserRequestAsync(request);
            await NativeMessagingHost.WriteResponseAsync(output, new { accepted = true });
        }
        catch (Exception ex)
        {
            await TryWriteNativeResponseAsync(output, new { accepted = false, error = ex.Message });
        }
    }

    private static async Task HandleSecondaryNativeMessagingLaunchAsync()
    {
        using Stream input = Console.OpenStandardInput();
        using Stream output = Console.OpenStandardOutput();
        try
        {
            BrowserDownloadRequest? request = await NativeMessagingHost.ReadRequestAsync(input);
            if (request == null)
                return;

            await NativeMessagingHost.ForwardToRunningInstanceAsync(request);
            SignalExistingInstance();
            await NativeMessagingHost.WriteResponseAsync(output, new { accepted = true });
        }
        catch (Exception ex)
        {
            await TryWriteNativeResponseAsync(output, new { accepted = false, error = ex.Message });
        }
    }

    private MainWindow LaunchMainWindow()
    {
        var window = new MainWindow();
        MainWindow = window;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        window.Show();
        return window;
    }

    private void ActivateMainWindow()
    {
        if (MainWindow is not MainWindow window)
            return;

        window.Show();
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.ActivateFromBrowserRequest();
    }

    private static bool HasArgument(IEnumerable<string> arguments, string value) =>
        arguments.Any(argument => string.Equals(argument, value, StringComparison.OrdinalIgnoreCase));

    private static bool HasNativeMessagingPipes()
    {
        IntPtr input = GetStdHandle(StandardInputHandle);
        IntPtr output = GetStdHandle(StandardOutputHandle);
        return input != IntPtr.Zero && input != new IntPtr(-1) &&
               output != IntPtr.Zero && output != new IntPtr(-1) &&
               GetFileType(input) == FileTypePipe &&
               GetFileType(output) == FileTypePipe;
    }

    private static void SignalExistingInstance()
    {
        try
        {
            using EventWaitHandle activationEvent = EventWaitHandle.OpenExisting(NativeMessagingHost.ActivationEventName);
            activationEvent.Set();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void RunBrowserRegistrationCommand(bool register)
    {
        try
        {
            var service = new BrowserIntegrationService();
            if (register)
            {
                AppSettings settings = LoadMaintenanceSettings();
                service.RegisterEnabledBrowsers(settings, settings.BrowserExtensionId);
            }
            else
                service.UnregisterBrowsers(LoadMaintenanceSettings().BrowserExtensionId);
            Environment.ExitCode = 0;
        }
        catch (Exception ex)
        {
            Environment.ExitCode = 1;
            TryWriteMaintenanceError(ex);
        }
        Shutdown(Environment.ExitCode);
    }

    private static AppSettings LoadMaintenanceSettings()
    {
        string settingsPath = AppSettings.SettingsFilePath;
        if (!File.Exists(settingsPath))
        {
            string legacyPath = Path.Combine(AppContext.BaseDirectory, "settings.json");
            if (!File.Exists(legacyPath))
                return new AppSettings();
            settingsPath = legacyPath;
        }

        AppSettings settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(settingsPath)) ?? new AppSettings();
        settings.CustomBrowsers ??= new List<CustomBrowserSettings>();
        return settings;
    }

    private static async Task TryWriteNativeResponseAsync(Stream output, object response)
    {
        try
        {
            await NativeMessagingHost.WriteResponseAsync(output, response);
        }
        catch (IOException)
        {
        }
    }

    private static void TryWriteMaintenanceError(Exception exception)
    {
        try
        {
            string directory = Path.GetDirectoryName(AppSettings.SettingsFilePath)!;
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "browser-registration.log"),
                $"{DateTimeOffset.Now:O} {exception}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (MainWindow is MainWindow window)
            window.SaveDownloadsHistory();
        _activationWait?.Unregister(null);
        _activationEvent?.Dispose();
        if (_ownsMutex)
            _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(IntPtr hFile);
}
