using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Windows.ApplicationModel.Activation;

namespace Jolta;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        try
        {
            var current = AppInstance.GetCurrent();
            current.Activated += OnAppInstanceActivated;
            var activated = current.GetActivatedEventArgs();
            if (activated.Kind == ExtendedActivationKind.Protocol &&
                activated.Data is IProtocolActivatedEventArgs proto &&
                proto.Uri is not null)
            {
                LaunchOptions.Current.SetMailtoUriIfValid(proto.Uri);
            }
        }
        catch
        {
            // Ignore when running without Windows App Lifecycle support.
        }

        _window = new MainWindow();
        _window.Activate();
    }

    private void OnAppInstanceActivated(object? sender, AppActivationArguments args)
    {
        if (_window is null) return;
        Uri? mailtoUri = null;
        if (args.Kind == ExtendedActivationKind.Protocol &&
            args.Data is IProtocolActivatedEventArgs proto &&
            proto.Uri is not null &&
            string.Equals(proto.Uri.Scheme, "mailto", StringComparison.OrdinalIgnoreCase))
        {
            mailtoUri = proto.Uri;
        }
        else if (args.Kind == ExtendedActivationKind.Launch &&
            args.Data is ILaunchActivatedEventArgs launchArgs &&
            !string.IsNullOrWhiteSpace(launchArgs.Arguments))
        {
            var trimmed = launchArgs.Arguments.Trim().Trim('"');
            if (trimmed.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
            {
                mailtoUri = parsed;
            }
        }

        _window.DispatcherQueue.TryEnqueue(() =>
        {
            _window.BringToFront();
            if (mailtoUri is not null)
            {
                _window.OpenMailtoCompose(mailtoUri);
            }
        });
    }
}
