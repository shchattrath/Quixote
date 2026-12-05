using Microsoft.UI.Xaml;
using Microsoft.UI.Windowing;
using Quixote.Host;

namespace Quixote.App;

public partial class App : Application
{
  private Window? _window;
  private QuixoteHostSession? _hostSession;
  private bool _shutdownStarted;

  public App()
  {
    InitializeComponent();
  }

  internal string? WebUiUrl => _hostSession?.WebUiUrl;
  internal string? HostStartupError { get; private set; }

  protected override void OnLaunched(LaunchActivatedEventArgs args)
  {
    _ = LaunchAsync();
  }

  private async Task LaunchAsync()
  {
    try
    {
      _hostSession = await QuixoteHostSession.StartAsync(QuixoteHostOptions.CreateDefault());
    }
    catch (Exception error)
    {
      HostStartupError = error.Message;
      Console.Error.WriteLine(error);
    }

    try
    {
      _window = new MainWindow();
      _window.AppWindow.Closing += OnWindowClosing;
      _window.Activate();
    }
    catch (Exception error)
    {
      HostStartupError = error.Message;
      Console.Error.WriteLine(error);
      if (_hostSession is not null)
      {
        try
        {
          await _hostSession.DisposeAsync();
        }
        catch (Exception shutdownError)
        {
          Console.Error.WriteLine(shutdownError);
        }
        _hostSession = null;
      }
    }
  }

  private void OnWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
  {
    if (_hostSession is null)
    {
      return;
    }

    args.Cancel = true;
    if (_shutdownStarted)
    {
      return;
    }

    _shutdownStarted = true;
    _ = ShutdownAsync();
  }

  private async Task ShutdownAsync()
  {
    try
    {
      var hostSession = _hostSession;
      _hostSession = null;
      if (hostSession is not null)
      {
        await hostSession.DisposeAsync();
      }
    }
    catch (Exception error)
    {
      Console.Error.WriteLine(error);
    }
    finally
    {
      _window?.DispatcherQueue.TryEnqueue(() => _window?.Close());
    }
  }
}
