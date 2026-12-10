using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Windows.ApplicationModel.Activation;

namespace Jolta;

public static class Program
{
    /// <summary>Started explicitly on line 1 of Main() for managed launch timing.</summary>
    public static readonly Stopwatch LaunchClock = new();

    [STAThread]
    public static void Main(string[] args)
    {
        LaunchClock.Start();
        LaunchOptions.Parse(args);
        WinRT.ComWrappersSupport.InitializeComWrappers();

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
    /// Extracts the first <c>mailto:</c> URI from a raw Windows command line string
    /// (such as <c>ILaunchActivatedEventArgs.Arguments</c> on redirected portable launches).
    /// </summary>
    public static Uri? TryParseMailtoFromCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return null;
        foreach (var token in SplitCommandLine(commandLine))
        {
            if (token.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(token, UriKind.Absolute, out var uri))
            {
                return uri;
            }
        }
        return null;
    }

    private static List<string> SplitCommandLine(string commandLine)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < commandLine.Length; i++)
        {
            char c = commandLine[i];
            if (c == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes && char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }
        if (current.Length > 0)
        {
            result.Add(current.ToString());
        }
        return result;
    }

    public static void Parse(string[] args)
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
        Current = opts;
    }
}
