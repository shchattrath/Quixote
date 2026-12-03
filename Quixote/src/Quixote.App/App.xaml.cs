using Microsoft.UI.Xaml;
using Quixote.Host;

namespace Quixote.App;

public partial class App : Application
{
  private Window? _window;
  private QuixoteHostSession? _hostSession;

  public App()
  {
    InitializeComponent();
  }

  internal string? WebUiUrl => _hostSession?.WebUiUrl;
  internal string? HostStartupError { get; private set; }

  protected override async void OnLaunched(LaunchActivatedEventArgs args)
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

    _window = new MainWindow();
    _window.Closed += OnWindowClosed;
    _window.Activate();
  }

  private void OnWindowClosed(object sender, WindowEventArgs args)
  {
    if (_hostSession is null)
    {
      return;
    }

    try
    {
      Task.Run(async () => await _hostSession.DisposeAsync()).Wait(TimeSpan.FromSeconds(10));
    }
    catch (Exception error)
    {
      Console.Error.WriteLine(error);
    }
  }
}
