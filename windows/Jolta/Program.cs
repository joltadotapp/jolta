using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Windows.ApplicationModel.Activation;

namespace Jolta;

public static class Program
{
    /// <summary>Started explicitly on line 1 of Main() for managed launch timing.</summary>
    public static readonly Stopwatch LaunchClock = new();

    private static readonly object NotificationGate = new();
    private static AppNotificationActivatedEventArgs? _pendingNotificationActivation;
    private static Action<AppNotificationActivatedEventArgs>? _notificationConsumer;

    /// <summary>True when <c>AppNotificationManager.Default.Register()</c> ran at startup.</summary>
    public static bool AppNotificationsRegistered { get; private set; }

    /// <summary>
    /// Attaches the single runtime notification router and immediately delivers any cold-start
    /// activation captured before the main window was ready.
    /// </summary>
    public static void AttachNotificationConsumer(Action<AppNotificationActivatedEventArgs> consumer)
    {
        AppNotificationActivatedEventArgs? pending;
        lock (NotificationGate)
        {
            _notificationConsumer = consumer;
            pending = _pendingNotificationActivation;
            _pendingNotificationActivation = null;
        }
        if (pending is not null)
        {
            consumer(pending);
        }
    }

    public static void DetachNotificationConsumer()
    {
        lock (NotificationGate)
        {
            _notificationConsumer = null;
            _pendingNotificationActivation = null;
        }
    }

    public static void UnregisterAppNotifications()
    {
        DetachNotificationConsumer();
        if (!AppNotificationsRegistered) return;
        AppNotificationsRegistered = false;
        try
        {
            var manager = AppNotificationManager.Default;
            manager.NotificationInvoked -= OnEarlyNotificationInvoked;
            manager.Unregister();
        }
        catch
        {
            // Ignore teardown errors when the notification service is shutting down.
        }
    }

    private static void OnEarlyNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        Action<AppNotificationActivatedEventArgs>? consumer;
        lock (NotificationGate)
        {
            consumer = _notificationConsumer;
            if (consumer is null)
            {
                _pendingNotificationActivation = args;
                return;
            }
        }
        consumer(args);
    }

    private static void RegisterAppNotificationsEarly()
    {
        var opts = LaunchOptions.Current;
        if (opts.LeakCheckDonePath is not null || opts.AutoExitMs > 0)
        {
            return;
        }
        try
        {
            if (!AppNotificationManager.IsSupported()) return;
            var manager = AppNotificationManager.Default;
            manager.NotificationInvoked += OnEarlyNotificationInvoked;
            if (Platform.WindowsNotifier.IsPackaged)
            {
                manager.Register();
            }
            else
            {
                string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "jolta.ico");
                if (File.Exists(iconPath))
                {
                    try { manager.Register("Jolta", new Uri(iconPath)); }
                    catch { manager.Register(); }
                }
                else
                {
                    manager.Register();
                }
            }
            AppNotificationsRegistered = true;
        }
        catch
        {
            AppNotificationsRegistered = false;
        }
    }

    [STAThread]
    public static void Main(string[] args)
    {
        LaunchClock.Start();
        LaunchOptions.Parse(args);
        WinRT.ComWrappersSupport.InitializeComWrappers();

        // Windows App SDK requires subscribing NotificationInvoked and calling Register()
        // before GetActivatedEventArgs() so cold-start toast activations are delivered.
        RegisterAppNotificationsEarly();

        if (TryHandleAppLifecycleActivation())
        {
            return;
        }

        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
    }

    /// <summary>
    /// Reads Windows App SDK protocol activation (e.g. <c>mailto:</c>) and redirects
    /// protocol activations to an already-running instance for the same data folder.
    /// Returns true if activation was redirected and this process should exit.
    /// </summary>
    private static bool TryHandleAppLifecycleActivation()
    {
        try
        {
            var activated = AppInstance.GetCurrent().GetActivatedEventArgs();
            if (activated.Kind == ExtendedActivationKind.Protocol &&
                activated.Data is IProtocolActivatedEventArgs proto &&
                proto.Uri is not null)
            {
                LaunchOptions.Current.SetMailtoUriIfValid(proto.Uri);
            }
            else if (activated.Kind == ExtendedActivationKind.AppNotification &&
                activated.Data is AppNotificationActivatedEventArgs notifArgs)
            {
                lock (NotificationGate)
                {
                    _pendingNotificationActivation ??= notifArgs;
                }
            }

            // Skip single-instance redirection for headless test/leak-check runs.
            var opts = LaunchOptions.Current;
            if (opts.LeakCheckDonePath is not null || opts.AutoExitMs > 0)
            {
                return false;
            }

            string normDir = Path.GetFullPath(opts.DataDir).TrimEnd('\\').ToLowerInvariant();
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normDir)))[..16];
            var mainInstance = AppInstance.FindOrRegisterForKey($"Jolta-{hash}");
            if (!mainInstance.IsCurrent)
            {
                mainInstance.RedirectActivationToAsync(activated).AsTask().GetAwaiter().GetResult();
                return true;
            }
        }
        catch
        {
            // Never block startup if Windows App Lifecycle APIs are unavailable.
        }
        return false;
    }
}

public sealed class LaunchOptions
{
    public static LaunchOptions Current { get; private set; } = new();

    public string DataDir { get; private set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Jolta");
    public string InitialQuery { get; private set; } = "";
    public bool OpenFirst { get; private set; }
    public bool ScrollTest { get; private set; }
    public string? TimingLogPath { get; private set; }
    public string? LeakCheckDonePath { get; private set; }
    public bool StartLight { get; private set; }
    public bool StartDark { get; private set; }
    public int AutoExitMs { get; private set; }
    public Uri? MailtoUri { get; private set; }

    public void SetMailtoUriIfValid(Uri uri)
    {
        if (string.Equals(uri.Scheme, "mailto", StringComparison.OrdinalIgnoreCase))
        {
            MailtoUri = uri;
        }
    }

    /// <summary>
    /// Extracts the <c>mailto:</c> URI from a raw Windows command line string
    /// (such as <c>ILaunchActivatedEventArgs.Arguments</c> on redirected portable launches)
    /// using Win32 <c>CommandLineToArgvW</c> and the same option parser as cold launch.
    /// </summary>
    public static Uri? TryParseMailtoFromCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return null;
        var argv = SplitCommandLineWindows(commandLine);
        return argv.Length == 0 ? null : ParseArgs(argv).MailtoUri;
    }

    private static string[] SplitCommandLineWindows(string commandLine)
    {
        IntPtr argvPtr = CommandLineToArgvW(commandLine, out int argc);
        if (argvPtr == IntPtr.Zero || argc <= 0) return Array.Empty<string>();
        try
        {
            var result = new string[argc];
            for (int i = 0; i < argc; i++)
            {
                IntPtr strPtr = Marshal.ReadIntPtr(argvPtr, i * IntPtr.Size);
                result[i] = Marshal.PtrToStringUni(strPtr) ?? "";
            }
            return result;
        }
        finally
        {
            LocalFree(argvPtr);
        }
    }

    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CommandLineToArgvW(string lpCmdLine, out int pNumArgs);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static void Parse(string[] args)
    {
        Current = ParseArgs(args);
    }

    private static LaunchOptions ParseArgs(string[] args)
    {
        var opts = new LaunchOptions();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--data-dir" when i + 1 < args.Length:
                    opts.DataDir = args[++i];
                    break;
                case "--query" when i + 1 < args.Length:
                    opts.InitialQuery = args[++i];
                    break;
                case "--open-first":
                    opts.OpenFirst = true;
                    break;
                case "--scroll-test":
                    opts.ScrollTest = true;
                    break;
                case "--timing-log" when i + 1 < args.Length:
                    opts.TimingLogPath = args[++i];
                    break;
                case "--leak-check" when i + 1 < args.Length:
                    opts.LeakCheckDonePath = args[++i];
                    opts.OpenFirst = true;
                    break;
                case "--light":
                    opts.StartLight = true;
                    break;
                case "--dark":
                    opts.StartDark = true;
                    break;
                case "--auto-exit-ms" when i + 1 < args.Length && int.TryParse(args[++i], out var ms):
                    opts.AutoExitMs = ms;
                    break;
                default:
                    if (args[i].StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) &&
                        Uri.TryCreate(args[i], UriKind.Absolute, out var uri))
                    {
                        opts.SetMailtoUriIfValid(uri);
                    }
                    break;
            }
        }
        return opts;
    }
}
