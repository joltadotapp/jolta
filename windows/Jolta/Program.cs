using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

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
        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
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
            }
        }
        Current = opts;
    }
}
